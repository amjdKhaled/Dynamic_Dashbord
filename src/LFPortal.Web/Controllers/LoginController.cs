using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using LFPortal.Application.Interfaces;
using LFPortal.Domain.Exceptions;
using LFPortal.Infrastructure.OAuth;
using LFPortal.Infrastructure.Options;
using LFPortal.Web.Middleware;
using LFPortal.Web.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace LFPortal.Web.Controllers;

/// <summary>
/// Handles sign-in for the Dashboard portal.
/// </summary>
/// <remarks>
/// <para>
/// <b>Repository password flow:</b>  In <c>RepositoryPassword</c> mode,
/// <c>GET /Login</c> renders a credential form. A valid POST obtains and caches a
/// per-session Repository API token; the submitted password is not retained.
/// </para>
/// <para>
/// <b>LFDS OAuth2 Authorization Code flow (SSO):</b>  When <c>Laserfiche:Sso:LfdsBaseUrl</c>
/// is configured, <c>GET /Login</c> transparently redirects to <c>/Login/StartSso</c>,
/// which initiates a PKCE Authorization Code exchange with LFDS.  The callback
/// <c>GET /Login/Callback</c> validates the response and caches the resulting Bearer token
/// before redirecting to the originally requested URL.  If SSO fails the browser returns
/// to the password form via <c>/Login?ssoFailed=true</c>.
/// </para>
/// <para>
/// <c>GET /Login/SignOut</c> invalidates cached tokens for the current session and
/// redirects to the Login page; it does <em>not</em> log the user out of LFDS.
/// </para>
/// </remarks>
public sealed class LoginController : Controller
{
    // Session key written here, read by the guard middleware.
    internal const string SessionKeyOAuthPendingState = "OAuth_PendingState";
    internal const string SessionKeyAuthenticatedUser = "AuthenticatedLaserficheUser";

    private readonly ILaserficheAuthService     _authService;
    private readonly IRepositoryContext         _repositoryContext;
    private readonly ISessionCredentialStore    _sessionCredentialStore;
    private readonly IOAuthStateStore           _oAuthStateStore;
    private readonly IOAuthTransactionCookie    _oAuthTransactionCookie;
    private readonly IOptionsMonitor<LaserficheOptions> _options;
    private readonly ILogger<LoginController>   _logger;

    /// <summary>Initialises the controller.</summary>
    public LoginController(
        ILaserficheAuthService       authService,
        IRepositoryContext           repositoryContext,
        ISessionCredentialStore      sessionCredentialStore,
        IOAuthStateStore             oAuthStateStore,
        IOAuthTransactionCookie      oAuthTransactionCookie,
        IOptionsMonitor<LaserficheOptions> options,
        ILogger<LoginController>     logger)
    {
        _authService             = authService;
        _repositoryContext       = repositoryContext;
        _sessionCredentialStore  = sessionCredentialStore;
        _oAuthStateStore         = oAuthStateStore;
        _oAuthTransactionCookie  = oAuthTransactionCookie;
        _options                 = options;
        _logger                  = logger;
    }

    // ------------------------------------------------------------------ //
    // GET /Login                                                           //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Renders the sign-in form, or transparently redirects to LFDS SSO when
    /// <c>Laserfiche:Sso:LfdsBaseUrl</c> is configured.
    /// Pass <c>?ssoFailed=true</c> to suppress the SSO redirect and display the form.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Index(
        bool   ssoFailed         = false,
        string? ssoFailure       = null,
        string? returnUrl        = null,
        CancellationToken cancellationToken = default)
    {
        var opts = _options.CurrentValue;

        if (opts.AuthenticationMode == LaserficheAuthenticationMode.LfdsSso &&
            opts.Sso.IsConfigured && !ssoFailed)
        {
            // A browser that last signed in on the password page goes back there, not to LFDS.
            if (CameFromPasswordPage(returnUrl))
                return RedirectToAction(nameof(Password), new
                {
                    returnUrl,
                    sessionExpired = HttpContext.Request.Query["sessionExpired"] == "true" ? "true" : null,
                });
            return RedirectToAction("StartSso", new { returnUrl });
        }

        var repo = await _repositoryContext.GetActiveRepositoryAsync(cancellationToken);
        var vm   = new LoginViewModel
        {
            ErrorMessage = HttpContext.Request.Query["sessionExpired"] == "true"
                ? "انتهت جلسة Laserfiche. سجّل الدخول للعودة إلى الصفحة التي كنت تعرضها." : null,
            ActiveRepository     = repo.RepositoryId,
            AllowRepositoryInput = AllowRepositoryInput(),
            SubmittedRepository  = repo.RepositoryId,
            SsoFailed            = ssoFailed &&
                opts.AuthenticationMode == LaserficheAuthenticationMode.LfdsSso &&
                opts.Sso.IsConfigured,
            SsoFailureReason     = ssoFailed &&
                opts.AuthenticationMode == LaserficheAuthenticationMode.LfdsSso &&
                opts.Sso.IsConfigured
                ? DescribeSsoFailure(ssoFailure)
                : null,
            IsRepositoryPasswordMode =
                opts.AuthenticationMode == LaserficheAuthenticationMode.RepositoryPassword,
            ReturnUrl = IsLocalUrl(returnUrl) ? returnUrl : null,
        };
        return View(vm);
    }

    // ------------------------------------------------------------------ //
    // GET /Login/Password                                                  //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// The username / password sign-in page: a second way in for people without the Web Client.
    /// It never redirects to LFDS by itself. The repository is a list (the configured one first);
    /// the account type is a list (repository, Windows) and a small «الدخول بحساب LFDS» check box.
    /// A browser that signed in here with LFDS remembers that account: the page then shows
    /// «مرحبًا بعودتك» with its name and only a password field, and signs in as that account
    /// with its password, whatever LFDS session the browser has open.
    /// <c>other=true</c> («الدخول بحساب آخر») forgets it and shows the form.
    /// </summary>
    [HttpGet("/Login/Password")]
    public async Task<IActionResult> Password(
        string? returnUrl = null,
        string? sessionExpired = null,
        bool other = false,
        CancellationToken cancellationToken = default)
    {
        var repositories = await SignInRepositoriesAsync(cancellationToken);
        var repo = await _repositoryContext.GetActiveRepositoryAsync(cancellationToken);
        var local = IsLocalUrl(returnUrl) ? returnUrl : null;

        RememberedLfdsAccount? remembered = null;
        var canResume = false;
        if (other)
        {
            ForgetRememberedLfds();
            await EndKeptSessionAsync();
        }
        else if (SsoIsOn())
        {
            remembered = ReadRememberedLfds();
            canResume = remembered is not null && await KeptSessionAsync(remembered, cancellationToken) is not null;
            // A kept session whose time is up: say so, and the card asks for the password.
            if (!canResume && HttpContext.Session.GetString(SessionKeyKeptUser) is not null)
            {
                await EndKeptSessionAsync();
                sessionExpired = "true";
            }
        }

        return View("Index", new LoginViewModel
        {
            PasswordPage         = true,
            Repositories         = repositories,
            ActiveRepository     = repo.RepositoryId,
            AllowRepositoryInput = true,
            SubmittedRepository  = Pick(repositories, _options.CurrentValue.RepositoryId) ??
                                   repositories.FirstOrDefault() ?? repo.RepositoryId,
            SelectedAccountType  = LoginAccountType.Repository,
            // An open (kept) session needs no "session ended" notice.
            ErrorMessage         = sessionExpired == "true" && !canResume
                ? "انتهت الجلسة. سجّل الدخول للعودة إلى الصفحة التي كنت تعرضها." : null,
            ReturnUrl            = local,
            RememberedName      = remembered?.Name,
            RememberedRepository = remembered?.Repository,
            CanResume            = canResume,
        });
    }

    // ------------------------------------------------------------------ //
    // POST /Login/Resume                                                   //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// «تسجيل الدخول» on the «مرحبًا بعودتك» card while the remembered account's Laserfiche
    /// session is still open (signed out of the dashboard only): signs it back in with that
    /// session, no password. Once the session has ended the card asks for the password.
    /// </summary>
    [HttpPost("/Login/Resume")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Resume(string? returnUrl, CancellationToken cancellationToken)
    {
        var remembered = SsoIsOn() ? ReadRememberedLfds() : null;
        var kept = remembered is null ? null : await KeptSessionAsync(remembered, cancellationToken);
        if (kept is null)
        {
            await EndKeptSessionAsync();
            return RedirectToAction(nameof(Password), new
            {
                returnUrl = IsLocalUrl(returnUrl) ? returnUrl : null,
                sessionExpired = "true",
            });
        }

        var (user, repoId) = kept.Value;
        HttpContext.Session.Remove(SessionKeyKeptUser);
        HttpContext.Session.Remove(SessionKeyKeptRepository);
        HttpContext.Session.SetString(RepositorySessionMiddleware.SessionKeyRepositoryId, repoId);
        HttpContext.Session.SetString(SessionAuthGuardMiddleware.SessionKeyAuthenticatedRepoId, repoId);
        HttpContext.Session.Remove(RepositorySessionMiddleware.SessionKeySource);
        await EstablishDashboardIdentityAsync(user, repoId,
            DashboardAuthenticationDefaults.PasswordAuthenticationMethod);
        RememberPasswordPage();

        _logger.LogInformation("Login: {User} resumed the open session for repository {RepoId}.", user, repoId);
        return IsLocalUrl(returnUrl)
            ? LocalRedirect(returnUrl!)
            : RedirectToAction("Index",
                IsDynamicDashboardIisInstance() ? "DynamicDashboard" : "Dashboard");
    }

    // ------------------------------------------------------------------ //
    // POST /Login                                                          //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Validates the submitted credentials against the active Laserfiche repository
    /// and, on success, establishes the session authentication state.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(
        LoginInputModel   input,
        CancellationToken cancellationToken)
    {
        var repo = await _repositoryContext.GetActiveRepositoryAsync(cancellationToken);
        var opts = _options.CurrentValue;
        var passwordPage = input.PasswordPage;
        // «الدخول بحساب LFDS» replaced the LFDS entry of the account type list.
        if (input.UseLfds) input.AccountType = LoginAccountType.DirectoryServer;
        // The password page always offers the repository list, even in a browser that came from
        // the Web Client before; the posted choice must be one of the server's repositories.
        IReadOnlyList<string> repositories = passwordPage
            ? await SignInRepositoriesAsync(cancellationToken)
            : [];
        var allowRepoInput = passwordPage || AllowRepositoryInput();
        var repoId = allowRepoInput && !string.IsNullOrWhiteSpace(input.Repository)
            ? input.Repository.Trim()
            : repo.RepositoryId;
        var listed = Pick(repositories, repoId);
        if (listed is not null) repoId = listed;

        LoginViewModel ViewWithError(string? error) => new()
        {
            PasswordPage         = passwordPage,
            Repositories         = repositories,
            ActiveRepository     = repoId,
            AllowRepositoryInput = allowRepoInput,
            SubmittedRepository  = repoId,
            SubmittedUsername    = input.Username,
            SelectedAccountType  = input.AccountType,
            ErrorMessage         = error,
            IsRepositoryPasswordMode = opts.AuthenticationMode ==
                LaserficheAuthenticationMode.RepositoryPassword,
            ReturnUrl = input.ReturnUrl,
            // A failed try from the «مرحبًا بعودتك» card comes back to the card.
            RememberedName       = passwordPage && input.Remembered ? input.Username : null,
            RememberedRepository = passwordPage && input.Remembered ? repoId : null,
        };

        if (!ModelState.IsValid)
            return View("Index", ViewWithError(null));

        if (passwordPage && repositories.Count > 0 && listed is null)
            return View("Index", ViewWithError("اختر مستودعًا من القائمة."));

        // Explicit namespace selection avoids authenticating a migrated LFDS user
        // against a same-named repository account. Never retry another identity.
        var loginUsername = input.Username.Trim();
        if (input.AccountType == LoginAccountType.DirectoryServer &&
            !loginUsername.EndsWith("@LFDS", StringComparison.OrdinalIgnoreCase))
            loginUsername += "@LFDS";

        if (string.IsNullOrWhiteSpace(repoId))
        {
            return View(ViewWithError(
                "Enter the name of the Laserfiche repository to sign in to."));
        }


        // The newly provisioned dynamic_dashboard IIS instance has its own settings.
        // A missing/invalid ServerUrl otherwise becomes a relative token URI and
        // HttpClient throws InvalidOperationException, previously shown as a
        // misleading "unexpected error contacting Laserfiche server".
        if (!Uri.TryCreate(opts.ServerUrl, UriKind.Absolute, out var apiServer) ||
            (apiServer.Scheme != Uri.UriSchemeHttp && apiServer.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(apiServer.Host))
        {
            _logger.LogWarning(
                "Login blocked: Laserfiche ServerUrl is missing or invalid for this IIS instance.");
            return View(ViewWithError(
                "Laserfiche API Server URL is not configured or invalid for this Dashboard. " +
                "Open Settings on this site, enter the Laserfiche server URL and repository, " +
                "save, then test the connection. / " +
                "رابط خادم Laserfiche غير مُعدّ أو غير صالح في هذا الموقع. " +
                "افتح الإعدادات واضبط رابط الـ API والمستودع ثم اختبر الاتصال."));
        }

        // Key too: the token is cached under Key, and every later request looks it up under the
        // repository now stored in the session (repoId). Keeping the old Key (e.g. the configured
        // "demo" after a sign-out, or "Demo" when isb is chosen) loses the token on the next page.
        var targetRepo = repo with { Key = repoId, RepositoryId = repoId, DisplayName = repoId };

        // Establish a stable per-browser cache scope before acquiring the token.
        // This prevents a direct-login token from ever using the process-wide cache.
        HttpContext.Session.SetString(
            RepositorySessionMiddleware.SessionKeyRepositoryId,
            repoId);

        _logger.LogInformation(
            "Login: authenticating user {Username} for repository {RepoId}.",
            loginUsername, repoId);

        bool success;
        try
        {
            success = await _authService.TryAuthenticateAsync(
                targetRepo,
                loginUsername,
                input.Password ?? string.Empty,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Login: error while authenticating for repository {RepoId}: {ErrorType} " +
                "(HResult=0x{HResult:X8}). ServerUrl={ServerUrl} Host={Host}.",
                repoId, ex.GetType().Name, ex.HResult,
                targetRepo.ServerUrl,
                Uri.TryCreate(targetRepo.ServerUrl, UriKind.Absolute, out var su) ? su.Host : "(invalid)");

            var classification = Diagnostics.LaserficheErrorClassifier.Classify(ex);
            if (classification.Code == "tls-error" &&
                Uri.TryCreate(targetRepo.ServerUrl, UriKind.Absolute, out var serverUri))
            {
                await Diagnostics.TlsCertificateInspector.InspectAndLogAsync(
                    serverUri, _logger, cancellationToken);
            }

            // On the password page a 403 means the account is not one of that repository's users.
            if (passwordPage && ex is LaserficheException { StatusCode: 403 })
                return View(ViewWithError(NoAccessToRepository(input.Username, repoId)));

            return View(ViewWithError(ClassifyLoginError(ex, repoId)));
        }

        if (!success)
        {
            _logger.LogInformation(
                "Login: invalid credentials submitted for repository {RepoId}.", repoId);
            if (passwordPage)
                return View(ViewWithError("اسم المستخدم أو كلمة المرور غير صحيحة."));
            return View(ViewWithError(
                input.AccountType == LoginAccountType.DirectoryServer
                    ? $"تعذر تسجيل الدخول بحساب Directory Server إلى {repoId}. تحقق من بيانات الحساب " +
                      "وربط المستخدم أو مجموعته بالمستودع في Laserfiche. / Unable to sign in with the LFDS account; " +
                      "verify its credentials and repository membership."
                    : $"Unable to sign in to {repoId}. Check the account type, username and password."));
        }

        HttpContext.Session.Remove("InteractiveSessionExpired");

        // ── Authentication succeeded ──────────────────────────────────────────

        // Direct Repository API password login deliberately retains only the token
        // cached by TryAuthenticateAsync. The submitted password dies with this request.
        await _sessionCredentialStore.ClearAsync(cancellationToken);

        HttpContext.Session.SetString(
            SessionAuthGuardMiddleware.SessionKeyAuthenticatedRepoId,
            repoId);

        await EstablishDashboardIdentityAsync(
            loginUsername,
            repoId,
            DashboardAuthenticationDefaults.PasswordAuthenticationMethod);

        if (passwordPage)
        {
            // A plain browser session from now on (not a Web Client one), and remember that this
            // browser uses the password page, so sign-out and an expired session come back here.
            HttpContext.Session.Remove(RepositorySessionMiddleware.SessionKeySource);
            HttpContext.Session.Remove(SessionKeyKeptUser);
            HttpContext.Session.Remove(SessionKeyKeptRepository);
            RememberPasswordPage();
            // An LFDS account is remembered for «مرحبًا بعودتك»; any other sign-in forgets it.
            var lfdsName = PortalAccountName.FromSignIn(loginUsername);
            if (input.AccountType == LoginAccountType.DirectoryServer && SsoIsOn() && lfdsName is not null)
                RememberLfds(repoId, lfdsName);
            else
                ForgetRememberedLfds();
        }

        _logger.LogInformation(
            "Login: session authenticated for repository {RepoId}.", repoId);

        return IsLocalUrl(input.ReturnUrl)
            ? LocalRedirect(input.ReturnUrl!)
            : RedirectToAction("Index",
                IsDynamicDashboardIisInstance() ? "DynamicDashboard" : "Dashboard");
    }

    [Microsoft.AspNetCore.Authorization.Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SwitchRepository(
        string repository, string? password,
        [FromServices] ILaserficheRepositoryService repositories,
        CancellationToken cancellationToken)
    {
        if (User.Identity?.IsAuthenticated != true ||
            HttpContext.Session.GetString("ExternalShare.Authenticated") == "true")
            return Unauthorized();

        var active = await _repositoryContext.GetActiveRepositoryAsync(cancellationToken);
        if (!string.Equals(User.FindFirstValue(DashboardAuthenticationDefaults.RepositoryClaimType),
                active.RepositoryId, StringComparison.OrdinalIgnoreCase))
            return StatusCode(409);

        if (!string.Equals(Request.Headers["X-Dashboard-Repository"].ToString(),
                active.RepositoryId, StringComparison.OrdinalIgnoreCase)) return StatusCode(409);
        repository = repository?.Trim() ?? "";
        if (repository.Length is 0 or > 200 || repository.Any(char.IsControl)) return BadRequest();
        bool arabic = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar";
        string T(string ar, string en) => arabic ? ar : en;
        var method = User.FindFirstValue(ClaimTypes.AuthenticationMethod);
        try
        {
            // Password sign-in validates the destination directly on the same server.
            // Some Laserfiche accounts cannot enumerate the server's repository catalog.
            var targetId = repository;
            if (method != DashboardAuthenticationDefaults.PasswordAuthenticationMethod)
            {
                var choices = await repositories.ListRepositoriesAsync(cancellationToken);
                var match = choices.FirstOrDefault(choice => string.Equals(
                    choice.RepositoryId, repository, StringComparison.OrdinalIgnoreCase));
                if (match is null) return NotFound();
                targetId = match.RepositoryId;
            }
            if (string.Equals(active.RepositoryId, targetId, StringComparison.OrdinalIgnoreCase))
                return Ok(new { url = Url.Action("Index", "DynamicDashboard") });

            if (method == DashboardAuthenticationDefaults.LfdsAuthenticationMethod &&
                _options.CurrentValue.Sso.IsConfigured)
            {
                var returnUrl = Url.Action("Index", "DynamicDashboard");
                // switchedFrom: when the new repository refuses this account, the callback signs
                // back in to this one and the board says why (ReturnAfterRefusedSwitch).
                return Ok(new { url = Url.Action(nameof(StartSso), new
                {
                    repository = targetId, returnUrl, switchedFrom = active.RepositoryId,
                }) });
            }

            var username = User.Identity?.Name;
            if (method != DashboardAuthenticationDefaults.PasswordAuthenticationMethod ||
                string.IsNullOrWhiteSpace(username))
                return Forbid();
            if (string.IsNullOrEmpty(password))
                return BadRequest(new { error = T("أدخل كلمة مرور حسابك الحالي.", "Enter your current account password.") });

            var target = active with { Key = targetId, RepositoryId = targetId, DisplayName = targetId };
            if (!await _authService.TryAuthenticateAsync(target, username, password, cancellationToken))
                return StatusCode(403, new { error = T("تعذر دخول حسابك إلى المستودع المحدد. تحقق من كلمة المرور والصلاحية.", "Could not sign in to the selected repository. Check your password and access.") });

            HttpContext.Session.SetString(RepositorySessionMiddleware.SessionKeyRepositoryId, targetId);
            HttpContext.Session.SetString(SessionAuthGuardMiddleware.SessionKeyAuthenticatedRepoId, targetId);
            HttpContext.Session.Remove("Archive.DynamicDashboardSelection");
            await EstablishDashboardIdentityAsync(username, targetId,
                DashboardAuthenticationDefaults.PasswordAuthenticationMethod);
            return Ok(new { url = Url.Action("Index", "DynamicDashboard") });
        }
        catch (LaserficheException ex) when (ex.StatusCode is 401 or 403 or 404)
        {
            if (ex.StatusCode == 403 && arabic &&
                method == DashboardAuthenticationDefaults.PasswordAuthenticationMethod)
                return StatusCode(403, new { error = NoAccessToRepository(User.Identity?.Name, repository) });
            return StatusCode(ex.StatusCode, new { error = T("تعذر دخول حسابك إلى المستودع المحدد.", "Could not sign in to the selected repository.") });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Repository switch failed ({ErrorType}).", ex.GetType().Name);
            return StatusCode(503, new { error = T("تعذر تبديل المستودع. حاول مرة أخرى.", "Could not switch repositories. Try again.") });
        }
    }

    private static bool IsDynamicDashboardIisInstance() =>
        string.Equals(Environment.GetEnvironmentVariable("DASHBOARD_INSTANCE_NAME"),
            "dynamic_dashboard", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ //
    // GET /Login/StartSso                                                  //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Initiates the LFDS OAuth2 Authorization Code + PKCE flow.
    /// Generates a cryptographically random <c>state</c> and PKCE pair, stores them
    /// server-side, writes the state to the session (CSRF binding), then redirects the
    /// browser to the Repository API authorization endpoint. The Repository API
    /// performs the LFDS/WebSTS interaction.
    /// </summary>
    [HttpGet("/Login/StartSso")]
    public async Task<IActionResult> StartSso(
        string? returnUrl        = null,
        CancellationToken cancellationToken = default,
        string? repository       = null,
        bool forceLogin          = false,
        string? switchedFrom     = null)
    {
        var opts = _options.CurrentValue;

        if (opts.AuthenticationMode != LaserficheAuthenticationMode.LfdsSso)
        {
            _logger.LogInformation("[SSO] StartSso ignored because AuthenticationMode is {Mode}.",
                opts.AuthenticationMode);
            return RedirectToAction("Index", "Login", new { returnUrl });
        }

        if (!opts.Sso.IsConfigured)
        {
            _logger.LogWarning("[SSO] StartSso called but LFDS is not configured. Falling back to Login.");
            return RedirectToAction("Index", "Login");
        }

        var invalidKeys = opts.MarkdownConfigurationKeys();
        if (invalidKeys.Count > 0 || string.IsNullOrWhiteSpace(opts.SsoCallbackUrl))
        {
            var detail = invalidKeys.Count > 0
                ? "Invalid Markdown URL configuration: " + string.Join(", ", invalidKeys)
                : "Laserfiche:DashboardPublicBaseUrl is required for SSO.";
            _logger.LogCritical("[SSO] Cannot start SSO. {ConfigurationError}", detail);
            return RedirectToAction("Diagnostic", new { reason = "configuration_error", detail });
        }

        if (!string.IsNullOrWhiteSpace(opts.Sso.RedirectUri) &&
            !string.Equals(opts.Sso.RedirectUri.TrimEnd('/'), opts.SsoCallbackUrl,
                StringComparison.OrdinalIgnoreCase))
        {
            var detail = $"Redirect URI mismatch: Dashboard generated {opts.SsoCallbackUrl}, " +
                $"but configured expected callback is {opts.Sso.RedirectUri.TrimEnd('/')}. " +
                $"Laserfiche API must whitelist exactly {opts.SsoCallbackUrl}.";
            _logger.LogError("[SSO] {ConfigurationError}", detail);
            return RedirectToAction("Diagnostic", new { reason = "redirect_uri_mismatch", detail });
        }

        // A Web Client launch is an explicit "change account" boundary. The Web
        // Client may have changed users since the last Dashboard window, while the
        // Dashboard cookie/session is still alive. Invalidate the old token scope
        // before clearing the session so no token can cross that boundary.
        if (IsWebClientLaunch(returnUrl))
        {
            var oldUser = User?.Identity?.Name ??
                HttpContext.Session.GetString(SessionKeyAuthenticatedUser) ?? "(unknown)";
            var repositoryId = repository ?? HttpContext.Session.GetString(
                RepositorySessionMiddleware.SessionKeyRepositoryId);

            _logger.LogInformation(
                "[SSO] New Web Client launch. OldUser={OldUser}; invalidating previous Dashboard identity.",
                oldUser);
            await _authService.InvalidateCurrentSessionTokensAsync();
            if (User?.Identity?.IsAuthenticated == true ||
                HttpContext.Request.Cookies.ContainsKey(".Dashboard.Authentication"))
                await HttpContext.SignOutAsync(DashboardAuthenticationDefaults.Scheme);
            if (HttpContext.Request.Cookies.ContainsKey(OAuthTransactionCookie.CookieName))
                _oAuthTransactionCookie.Delete(HttpContext);
            await _sessionCredentialStore.ClearAsync(cancellationToken);
            HttpContext.Session.Clear();

            // Preserve only launch routing data written by RepositorySessionMiddleware.
            if (!string.IsNullOrWhiteSpace(repositoryId))
                HttpContext.Session.SetString(
                    RepositorySessionMiddleware.SessionKeyRepositoryId, repositoryId);
            HttpContext.Session.SetString(
                RepositorySessionMiddleware.SessionKeySource,
                RepositorySessionMiddleware.SourceWebClient);

            _logger.LogInformation(
                "[SSO] Cleared old Dashboard session for Web Client launch. Repository={RepositoryId}.",
                repositoryId ?? "(configured default)");
        }

        if (!string.IsNullOrWhiteSpace(repository))
            HttpContext.Session.SetString(
                RepositorySessionMiddleware.SessionKeyRepositoryId, repository.Trim());

        // Resolve active repository (populated by RepositorySessionMiddleware).
        var repo = await _repositoryContext.GetActiveRepositoryAsync(cancellationToken);

        // A repository switch names the repository it leaves, to come back to if the new one refuses.
        var cameFrom = CleanRepositoryId(switchedFrom);
        if (string.Equals(cameFrom, repo.RepositoryId, StringComparison.OrdinalIgnoreCase))
            cameFrom = null;

        // ── PKCE ─────────────────────────────────────────────────────────────
        var codeVerifier  = GenerateCryptoRandomBase64Url(byteCount: 64);  // 64 bytes → 86-char verifier
        var codeChallenge = ComputeS256Challenge(codeVerifier);

        // ── State (CSRF protection) ───────────────────────────────────────────
        var state = GenerateCryptoRandomBase64Url(byteCount: 32);          // 32 bytes → 43-char state

        // ── Redirect URI ──────────────────────────────────────────────────────
        var redirectUri = BuildCallbackUri(opts);

        // ── Server-side state entry ───────────────────────────────────────────
        var entry = new OAuthStateEntry
        {
            RepositoryId = repo.RepositoryId,
            ReturnUrl    = returnUrl ?? "/",
            CodeVerifier = codeVerifier,
            RedirectUri  = redirectUri,
            ExpiresAt    = DateTimeOffset.UtcNow.AddMinutes(10),
            SwitchedFrom = cameFrom,
        };
        _oAuthStateStore.Store(state, entry);

        var launchSource = HttpContext.Session.GetString(
            RepositorySessionMiddleware.SessionKeySource);
        var cookieWrite = _oAuthTransactionCookie.Write(HttpContext, new OAuthTransaction(
            state, codeVerifier, repo.RepositoryId, returnUrl ?? "/",
            DateTimeOffset.UtcNow, launchSource, redirectUri, cameFrom));

        // Bind state to this session so the callback can validate CSRF.
        HttpContext.Session.SetString(SessionKeyOAuthPendingState, state);

        _logger.LogInformation(
            "[SSO] OAuth correlation cookie. State={State}; CookieName={CookieName}; " +
            "CookieWritten={CookieWritten}; SameSite={SameSite}; Secure={Secure}; Path={Path}; " +
            "ExpiresUtc={ExpiresUtc:o}; Repository={Repository}; CallbackUrl={CallbackUrl}; " +
            "ReturnUrl={ReturnUrl}.",
            StateForLog(state),
            cookieWrite.CookieName,
            cookieWrite.Written,
            cookieWrite.SameSite,
            cookieWrite.Secure,
            cookieWrite.Path,
            cookieWrite.ExpiresUtc,
            repo.RepositoryId,
            redirectUri,
            returnUrl);

        if (!cookieWrite.Written)
        {
            _logger.LogError("[SSO] Correlation Set-Cookie header was not emitted; aborting authorization.");
            return RedirectToSsoDiagnostic("oauth_correlation_cookie_missing");
        }

        // Merge invariant: declare one authorizeUrl only. Logging and Redirect must
        // consume this exact value so conflict resolution cannot split the names again.
        var authorizeUrl = BuildAuthorizationUrl(
            opts, repo.RepositoryId, state, codeChallenge, redirectUri, forceLogin);

        _logger.LogInformation(
            "[SSO] Redirecting to Repository API authorize URL: {AuthorizeUrl} " +
            "(Repo={Repo}, RedirectUri={RedirectUri}, ForceLogin={ForceLogin})",
            authorizeUrl,
            repo.RepositoryId,
            redirectUri,
            forceLogin);

        return Redirect(authorizeUrl);
    }

    // ------------------------------------------------------------------ //
    // GET /Login/Callback                                                  //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Handles the LFDS authorization callback.
    /// Validates the state (CSRF + anti-replay), exchanges the authorization code for
    /// a Bearer token via PKCE, marks the session as authenticated, and redirects to
    /// the originally requested URL.
    /// </summary>
    [HttpGet("/Login/Callback")]
    public async Task<IActionResult> Callback(
        string? code             = null,
        string? state            = null,
        string? error            = null,
        string? errorDescription = null,
        CancellationToken cancellationToken = default)
    {
        var queryKeys = HttpContext.Request.Query.Keys
            .OrderBy(static key => key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _logger.LogInformation(
            "[SSO] Callback received. QueryKeys={QueryKeys}; CodePresent={CodePresent}; " +
            "State={State}; SessionAvailable={SessionAvailable}; SessionId={SessionId}.",
            queryKeys,
            !string.IsNullOrWhiteSpace(code),
            StateForLog(state),
            HttpContext.Session.IsAvailable,
            HttpContext.Session.Id);

        // ── LFDS returned an error ────────────────────────────────────────────
        if (!string.IsNullOrEmpty(error))
        {
            _logger.LogWarning(
                "[SSO] LFDS returned error in callback: {Error} — {Description}",
                error,
                errorDescription ?? "(no description)");
            return FallBackToLoginForm("provider_error", error);
        }

        // ── Code and state must both be present ───────────────────────────────
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state))
        {
            var reason = string.IsNullOrEmpty(code) ? "missing_code" : "missing_state";
            _logger.LogWarning("[SSO] Callback rejected: {FailureReason}.", reason);
            return FallBackToLoginForm(reason);
        }

        // The protected correlation cookie is authoritative across the LFDS round
        // trip. ASP.NET Session remains a compatibility fallback, not a dependency.
        var sessionState = HttpContext.Session.GetString(SessionKeyOAuthPendingState);
        var cookieResult = _oAuthTransactionCookie.Read(HttpContext);
        OAuthStateEntry? entry = null;

        if (cookieResult.IsValid && cookieResult.Transaction is { } transaction)
        {
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(transaction.State), Encoding.UTF8.GetBytes(state)))
                return RedirectToSsoDiagnostic("oauth_state_mismatch", transaction);

            entry = new OAuthStateEntry
            {
                RepositoryId = transaction.RepositoryId,
                ReturnUrl = transaction.ReturnUrl,
                CodeVerifier = transaction.CodeVerifier,
                RedirectUri = transaction.RedirectUri,
                ExpiresAt = transaction.CreatedAtUtc.AddMinutes(10),
                SwitchedFrom = transaction.SwitchedFrom,
            };
        }
        else if (!string.IsNullOrWhiteSpace(sessionState) &&
                 string.Equals(sessionState, state, StringComparison.Ordinal))
        {
            entry = _oAuthStateStore.TryConsume(state);
        }
        else
        {
            return RedirectToSsoDiagnostic(cookieResult.CookiePresent
                ? "oauth_correlation_cookie_invalid"
                : "oauth_correlation_cookie_missing");
        }

        _logger.LogInformation(
            "[SSO] Correlation lookup completed. State={State}; CookiePresent={CookiePresent}; " +
            "CookieValid={CookieValid}; Found={StateFound}; PkceVerifierPresent={PkceVerifierPresent}; " +
            "StoredRepository={StoredRepository}.",
            StateForLog(state),
            cookieResult.CookiePresent,
            cookieResult.IsValid,
            entry is not null,
            !string.IsNullOrWhiteSpace(entry?.CodeVerifier),
            entry?.RepositoryId ?? "(none)");
        if (entry is null)
        {
            // OAuthStateStore already logged the reason (expired / replay / unknown).
            return RedirectToSsoDiagnostic("oauth_correlation_cookie_missing");
        }

        if (string.IsNullOrWhiteSpace(entry.CodeVerifier))
        {
            _logger.LogError("[SSO] Callback rejected: stored PKCE verifier is missing.");
            return RedirectToSsoDiagnostic("pkce_verifier_missing", cookieResult.Transaction);
        }
        if (string.IsNullOrWhiteSpace(entry.RepositoryId))
            return RedirectToSsoDiagnostic("oauth_repository_missing", cookieResult.Transaction);

        // Clear pending state from session — successfully retrieved from store.
        HttpContext.Session.Remove(SessionKeyOAuthPendingState);

        // ── Repository consistency check ──────────────────────────────────────
        var activeRepo = await _repositoryContext.GetActiveRepositoryAsync(cancellationToken);
        var repo = activeRepo with
        {
            RepositoryId = entry.RepositoryId,
            DisplayName = entry.RepositoryId,
        };

        if (!string.IsNullOrEmpty(sessionState) && !string.IsNullOrEmpty(entry.RepositoryId) &&
            !string.Equals(activeRepo.RepositoryId, entry.RepositoryId, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "[SSO] Repository mismatch: state={StateRepo} active={ActiveRepo}. " +
                "Browser repository may have changed during the SSO flow.",
                entry.RepositoryId,
                repo.RepositoryId);
            return RedirectToSsoDiagnostic("repository_mismatch", cookieResult.Transaction);
        }

        var opts = _options.CurrentValue;

        // ── Token exchange ────────────────────────────────────────────────────
        bool success;
        try
        {
            _logger.LogInformation(
                "[SSO] Exchanging authorization code. Repository={Repository}; " +
                "TokenEndpoint={TokenEndpoint}; PkceVerifierPresent={PkceVerifierPresent}.",
                repo.RepositoryId,
                BuildTokenEndpointForLog(opts, repo.RepositoryId),
                true);
            success = await _authService.ExchangeAuthorizationCodeAsync(
                repo,
                code,
                entry.CodeVerifier,
                entry.RedirectUri,
                opts.Sso.ClientId,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "[SSO] Token exchange threw an exception for repository {Repo}.",
                repo.RepositoryId);
            if (IsUntrustedSamlToken(ex))
            {
                return RedirectToAction("Diagnostic", new
                {
                    reason = "saml_token_untrusted",
                    repositoryId = repo.RepositoryId,
                    tokenEndpoint = opts.GetSsoTokenEndpoint(repo.RepositoryId),
                    callbackUrl = entry.RedirectUri,
                });
            }
            if (IsNotARepositoryUser(ex) && !string.IsNullOrWhiteSpace(entry.SwitchedFrom))
                return ReturnAfterRefusedSwitch(entry.SwitchedFrom, repo.RepositoryId);
            return RedirectToSsoDiagnostic(
                "token_exchange_failed",
                cookieResult.Transaction,
                repo.RepositoryId,
                opts.GetSsoTokenEndpoint(repo.RepositoryId));
        }

        if (!success)
        {
            _logger.LogWarning(
                "[SSO] Token exchange returned failure for repository {Repo}. " +
                "Falling back to Login form.",
                repo.RepositoryId);
            return RedirectToSsoDiagnostic(
                "token_exchange_failed",
                cookieResult.Transaction,
                repo.RepositoryId,
                opts.GetSsoTokenEndpoint(repo.RepositoryId));
        }

        // ── Mark session as authenticated ─────────────────────────────────────
        HttpContext.Session.SetString(
            RepositorySessionMiddleware.SessionKeyRepositoryId,
            repo.RepositoryId);
        HttpContext.Session.SetString(
            SessionAuthGuardMiddleware.SessionKeyAuthenticatedRepoId,
            repo.RepositoryId);

        await EstablishDashboardIdentityAsync(
            identityName: null,
            repositoryId: repo.RepositoryId,
            authenticationMethod: DashboardAuthenticationDefaults.LfdsAuthenticationMethod);

        _logger.LogInformation(
            "[SSO] Repository session markers stored. ActiveRepositorySet={ActiveRepositorySet}; " +
            "AuthenticatedRepositorySet={AuthenticatedRepositorySet}; Repository={Repository}.",
            HttpContext.Session.GetString(RepositorySessionMiddleware.SessionKeyRepositoryId) is not null,
            HttpContext.Session.GetString(SessionAuthGuardMiddleware.SessionKeyAuthenticatedRepoId) is not null,
            repo.RepositoryId);

        // A plain browser (not a Web Client launch) that remembers an LFDS account came from the
        // «مرحبًا بعودتك» card: it keeps the password page, a sign-out button, and the account,
        // now named as LFDS signed it in. Otherwise this browser goes back to SSO by default.
        _logger.LogInformation("[SSO] Calling SignInAsync for repository {Repository}.", repo.RepositoryId);
        await EstablishDashboardIdentityAsync(
            identityName: HttpContext.Session.GetString(SessionKeyAuthenticatedUser),
            repositoryId: repo.RepositoryId,
            authenticationMethod: DashboardAuthenticationDefaults.LfdsAuthenticationMethod);
        _oAuthTransactionCookie.Delete(HttpContext);
        // Signed in through LFDS: this browser goes back to SSO by default. A remembered
        // password-page account stays remembered for the «مرحبًا بعودتك» card.
        ForgetPasswordPage();

        _logger.LogInformation(
            "[SSO] Callback authenticated user {Username} via LFDS for repository {Repo}.",
            HttpContext.Session.GetString(SessionKeyAuthenticatedUser) ?? "(token did not expose a username)",
            repo.RepositoryId);

        // ── Redirect to original destination ──────────────────────────────────
        var returnUrl = entry.ReturnUrl;
        if (!IsLocalUrl(returnUrl))
            returnUrl = Url.Action("Index", "Dashboard")!;

        _logger.LogInformation(
            "[SSO] Callback completed. Access token cached by exchange service; " +
            "SignInAsync completed; RedirectTarget={RedirectTarget}.",
            returnUrl);

        return LocalRedirect(returnUrl);
    }

    // ------------------------------------------------------------------ //
    // Error classification                                                 //
    // ------------------------------------------------------------------ //

    private static string ClassifyLoginError(Exception ex, string repoId)
    {
        if (ex is LaserficheException lex)
        {
            if (lex.StatusCode == 403)
                return "رفض Laserfiche طلب الدخول (HTTP 403). تحقق من ربط الحساب أو مجموعته بالمستودع " +
                       "وصلاحية الدخول والترخيص؛ هذا الرد لا يثبت أن كلمة المرور خاطئة. / " +
                       "Laserfiche denied sign-in. Verify repository access and licensing.";

            if (lex.StatusCode == 404)
                return $"Repository \"{repoId}\" was not found on the Laserfiche server. " +
                       "Check the repository name (it is case-sensitive).";

            if (lex.StatusCode >= 500)
            {
                var diagPart = lex.DiagnosticId is not null
                    ? $" Diagnostic ID: {lex.DiagnosticId}."
                    : string.Empty;
                return $"Authentication failed. Laserfiche API returned HTTP {lex.StatusCode}.{diagPart} " +
                       "Check server logs or contact your Laserfiche administrator.";
            }

            if (lex.StatusCode == 429)
                return "Laserfiche temporarily limited sign-in attempts. Wait about one minute, " +
                       "then click Sign In once. The Dashboard will not retry automatically.";

            return $"The Laserfiche server rejected the request (HTTP {lex.StatusCode}).";
        }

        return Diagnostics.LaserficheErrorClassifier.Classify(ex).Detail;
    }

    // ------------------------------------------------------------------ //
    // GET /Login/SignOut                                                   //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Clears the session authentication state and cached tokens, then redirects to the
    /// Login page.  Does <em>not</em> log the user out of LFDS or Laserfiche.
    /// </summary>
    [HttpGet("/Login/SignOut")]
    public async Task<IActionResult> SignOut(CancellationToken cancellationToken)
    {
        var repositoryId = HttpContext.Session.GetString(
            RepositorySessionMiddleware.SessionKeyRepositoryId);
        // Read before the sign-out below forgets who this was.
        var signedInWithPassword =
            User?.FindFirstValue(ClaimTypes.AuthenticationMethod) ==
                DashboardAuthenticationDefaults.PasswordAuthenticationMethod;
        // The remembered LFDS account of the «مرحبًا بعودتك» card leaves its Laserfiche session
        // open: until that token ends, the card signs it back in without the password.
        var signedInAs = User?.Identity?.Name;
        var remembered = ReadRememberedLfds();
        var keepSession = signedInWithPassword && SsoIsOn() && remembered is not null &&
            signedInAs is not null &&
            signedInAs.EndsWith("@LFDS", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(PortalAccountName.FromSignIn(signedInAs), remembered.Name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(repositoryId, remembered.Repository, StringComparison.OrdinalIgnoreCase);
        if (!keepSession)
            await _authService.InvalidateCurrentSessionTokensAsync();

        await HttpContext.SignOutAsync(DashboardAuthenticationDefaults.Scheme);
        _oAuthTransactionCookie.Delete(HttpContext);

        HttpContext.Session.Remove(SessionAuthGuardMiddleware.SessionKeyAuthenticatedRepoId);
        HttpContext.Session.Remove(RepositorySessionMiddleware.SessionKeyRepositoryId);
        HttpContext.Session.Remove(RepositorySessionMiddleware.SessionKeySource);
        HttpContext.Session.Remove(SessionKeyOAuthPendingState);
        await _sessionCredentialStore.ClearAsync(cancellationToken);
        HttpContext.Session.Clear();
        if (keepSession)
        {
            // Same ASP.NET session, same token scope: only these two markers remain.
            HttpContext.Session.SetString(SessionKeyKeptUser, signedInAs!);
            HttpContext.Session.SetString(SessionKeyKeptRepository, repositoryId!);
        }

        _logger.LogInformation(keepSession
            ? "Login: signed out; the remembered account's Laserfiche session stays open until it ends."
            : "Login: session authentication cleared (Change Account).");

        var options = _options.CurrentValue;
        // Someone who signed in on the password page signs in there again, never through LFDS.
        if (options.AuthenticationMode == LaserficheAuthenticationMode.LfdsSso &&
            options.Sso.IsConfigured &&
            (signedInWithPassword || HasPasswordPageMark()))
            return RedirectToAction(nameof(Password));

        if (options.AuthenticationMode == LaserficheAuthenticationMode.LfdsSso &&
            options.Sso.IsConfigured &&
            !string.IsNullOrWhiteSpace(repositoryId))
        {
            return RedirectToAction("StartSso", new
            {
                repository = repositoryId,
                returnUrl = $"/Dashboard?repository={Uri.EscapeDataString(repositoryId)}",
                forceLogin = true,
            });
        }

        return RedirectToAction("Index", "Login");
    }

    // ------------------------------------------------------------------ //
    // Private helpers                                                      //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Persists the Dashboard identity established by a successful Laserfiche
    /// password or LFDS authorization-code exchange.
    /// </summary>
    private Task EstablishDashboardIdentityAsync(
        string? identityName,
        string repositoryId,
        string authenticationMethod)
    {
        HttpContext.Session.Remove("InteractiveSessionExpired");
        var claims = new List<Claim>
        {
            new Claim(DashboardAuthenticationDefaults.RepositoryClaimType, repositoryId),
            new Claim(ClaimTypes.AuthenticationMethod, authenticationMethod),
        };

        // The password flow knows the submitted username. The LFDS token response
        // currently does not expose a verified username claim, so do not invent one.
        if (!string.IsNullOrWhiteSpace(identityName))
            claims.Add(new Claim(ClaimTypes.Name, identityName));

        var identity  = new ClaimsIdentity(claims, DashboardAuthenticationDefaults.Scheme);
        var principal = new ClaimsPrincipal(identity);

        return HttpContext.SignInAsync(
            DashboardAuthenticationDefaults.Scheme,
            principal,
            new AuthenticationProperties
            {
                IsPersistent = false,
                AllowRefresh = true,
                ExpiresUtc   = DateTimeOffset.UtcNow.AddHours(8),
            });
    }

    /// <summary>
    /// Repository selection is allowed only for direct browser sessions.
    /// Desktop / Web Client sessions carry their repository in the launch URL.
    /// </summary>
    private bool AllowRepositoryInput()
    {
        var source = HttpContext.Session.GetString(
            RepositorySessionMiddleware.SessionKeySource);
        return string.IsNullOrEmpty(source);
    }

    // ── Password page ─────────────────────────────────────────────────────────

    /// <summary>
    /// Marks a browser that signed in on the password page. It holds no identity, only which
    /// sign-in page to show next; a sign-in through LFDS removes it.
    /// </summary>
    internal const string PasswordPageCookie = ".Dashboard.SignInPage";
    private const string PasswordPageMark = "password";

    private bool HasPasswordPageMark() =>
        HttpContext.Request.Cookies[PasswordPageCookie] == PasswordPageMark;

    /// <summary>
    /// True when /Login should show the password page instead of starting LFDS: the browser
    /// signed in there last, and this is not a Web Client or Desktop launch.
    /// </summary>
    private bool CameFromPasswordPage(string? returnUrl) =>
        HasPasswordPageMark() &&
        string.IsNullOrEmpty(HttpContext.Session.GetString(RepositorySessionMiddleware.SessionKeySource)) &&
        !IsWebClientLaunch(returnUrl);

    private void RememberPasswordPage() =>
        HttpContext.Response.Cookies.Append(PasswordPageCookie, PasswordPageMark, new CookieOptions
        {
            HttpOnly = true,
            Secure = HttpContext.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
            Path = "/",
            Expires = DateTimeOffset.UtcNow.AddDays(30),
        });

    private void ForgetPasswordPage()
    {
        if (HasPasswordPageMark())
            HttpContext.Response.Cookies.Delete(PasswordPageCookie, new CookieOptions { Path = "/" });
    }

    // ── Remembered LFDS account («مرحبًا بعودتك») ─────────────────────────────

    /// <summary>
    /// Holds the repository and the name of the LFDS account that last signed in on the password
    /// page of this browser. It proves nothing: the card's button signs in through LFDS SSO,
    /// which decides who this is. It is only what the card shows.
    /// </summary>
    internal const string RememberedLfdsCookie = ".Dashboard.LfdsAccount";

    internal sealed record RememberedLfdsAccount(string Repository, string Name);

    /// <summary>Who signed out of the dashboard but kept the Laserfiche session (name@LFDS, repository).</summary>
    internal const string SessionKeyKeptUser = "KeptLfdsUser";
    internal const string SessionKeyKeptRepository = "KeptLfdsRepository";

    /// <summary>
    /// The kept session of the remembered account, while its token is still cached; null when
    /// there is none, it belongs to another account, or it has ended.
    /// </summary>
    private async Task<(string User, string Repository)?> KeptSessionAsync(
        RememberedLfdsAccount remembered, CancellationToken cancellationToken)
    {
        var user = HttpContext.Session.GetString(SessionKeyKeptUser);
        var repoId = HttpContext.Session.GetString(SessionKeyKeptRepository);
        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(repoId) ||
            !string.Equals(PortalAccountName.FromSignIn(user), remembered.Name, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(repoId, remembered.Repository, StringComparison.OrdinalIgnoreCase))
            return null;
        var repo = await _repositoryContext.GetActiveRepositoryAsync(cancellationToken);
        var target = repo with { Key = repoId, RepositoryId = repoId, DisplayName = repoId };
        return await _authService.HasCachedTokenAsync(target) ? (user, repoId) : null;
    }

    /// <summary>Ends a kept session for good (another account, or it has ended).</summary>
    private async Task EndKeptSessionAsync()
    {
        if (HttpContext.Session.GetString(SessionKeyKeptUser) is null) return;
        await _authService.InvalidateCurrentSessionTokensAsync();
        HttpContext.Session.Remove(SessionKeyKeptUser);
        HttpContext.Session.Remove(SessionKeyKeptRepository);
    }

    private bool SsoIsOn()
    {
        var opts = _options.CurrentValue;
        return opts.AuthenticationMode == LaserficheAuthenticationMode.LfdsSso && opts.Sso.IsConfigured;
    }

    private static bool Plain(string value) =>
        value.Length is > 0 and <= 200 && !value.Any(char.IsControl);

    private RememberedLfdsAccount? ReadRememberedLfds()
    {
        var raw = HttpContext.Request.Cookies[RememberedLfdsCookie];
        var parts = raw?.Split('|');
        if (parts is not { Length: 2 }) return null;
        try
        {
            var repository = Uri.UnescapeDataString(parts[0]).Trim();
            var name = Uri.UnescapeDataString(parts[1]).Trim();
            return Plain(repository) && Plain(name) ? new RememberedLfdsAccount(repository, name) : null;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private void RememberLfds(string repository, string name) =>
        HttpContext.Response.Cookies.Append(RememberedLfdsCookie,
            Uri.EscapeDataString(repository) + "|" + Uri.EscapeDataString(name), new CookieOptions
            {
                HttpOnly = true,
                Secure = HttpContext.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                IsEssential = true,
                Path = "/",
                Expires = DateTimeOffset.UtcNow.AddDays(30),
            });

    private void ForgetRememberedLfds()
    {
        if (HttpContext.Request.Cookies.ContainsKey(RememberedLfdsCookie))
            HttpContext.Response.Cookies.Delete(RememberedLfdsCookie, new CookieOptions { Path = "/" });
    }

    /// <summary>The server's repositories for the password page (empty when unreadable).</summary>
    private async Task<IReadOnlyList<string>> SignInRepositoriesAsync(CancellationToken cancellationToken)
    {
        var reader = HttpContext.RequestServices.GetService<ISignInRepositories>();
        return reader is null ? [] : await reader.ListAsync(cancellationToken);
    }

    /// <summary>The listed repository with this id, ignoring case, or null.</summary>
    private static string? Pick(IReadOnlyList<string> repositories, string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : repositories.FirstOrDefault(r => string.Equals(r, id.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>«الحساب X ليست له صلاحية على مستودع Y.» with the name as typed, without @LFDS.</summary>
    internal static string NoAccessToRepository(string? username, string repositoryId)
    {
        var name = PortalAccountName.FromSignIn(username) ?? username?.Trim() ?? "";
        return $"الحساب {name} ليست له صلاحية على مستودع {repositoryId}. " +
               "اختر مستودعًا آخر أو اطلب الصلاحية من مسؤول النظام.";
    }

    private bool IsWebClientLaunch(string? returnUrl)
    {
        if (string.Equals(
                HttpContext.Request.Query[RepositorySessionMiddleware.QueryParamSource].FirstOrDefault(),
                "webclient",
                StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(
                HttpContext.Session.GetString(RepositorySessionMiddleware.SessionKeySource),
                RepositorySessionMiddleware.SourceWebClient,
                StringComparison.OrdinalIgnoreCase))
            return true;

        return !string.IsNullOrWhiteSpace(returnUrl) &&
            returnUrl.Contains("source=webclient", StringComparison.OrdinalIgnoreCase);
    }


    /// <summary>
    /// Returns the deterministic OAuth2 redirect URI derived from DashboardPublicBaseUrl.
    /// </summary>
    private string BuildCallbackUri(LaserficheOptions opts)
    {
        return opts.SsoCallbackUrl;
    }

    private static bool IsUntrustedSamlToken(Exception exception) =>
        exception is LaserficheException { StatusCode: 403 } laserfiche &&
        (laserfiche.ResponseBody?.Contains("invalid or untrusted SAML token",
             StringComparison.OrdinalIgnoreCase) == true ||
         string.Equals(laserfiche.LFErrorCode, "9530", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The query key that tells the board a repository switch was refused, and by which repository.
    /// </summary>
    public const string NotInRepositoryQuery = "notInRepository";

    /// <summary>
    /// Laserfiche answers the code exchange with "Access denied. [9013]" when the account is not
    /// one of that repository's users.
    /// </summary>
    private static bool IsNotARepositoryUser(Exception exception) =>
        exception is LaserficheException { StatusCode: 403, LFErrorCode: "9013" };

    /// <summary>
    /// A repository switch went to a repository that refused this account. The old repository's
    /// sign-in ended when the switch started, so sign in there again (LFDS still knows the user, so
    /// nothing is asked) and land on the board, which shows «المستخدم … غير موجود في مستودع …»
    /// instead of the diagnostic page. The way back carries no switchedFrom, so it cannot loop.
    /// </summary>
    private RedirectToActionResult ReturnAfterRefusedSwitch(string previousRepository, string refusedRepository)
    {
        _logger.LogWarning(
            "[SSO] Repository {Refused} refused this account (not one of its users); signing in to {Previous} again.",
            refusedRepository, previousRepository);
        _oAuthTransactionCookie.Delete(HttpContext);
        var board = Url.Action("Index", "DynamicDashboard") ?? "/";
        var returnUrl = QueryHelpers.AddQueryString(board, NotInRepositoryQuery, refusedRepository);
        return RedirectToAction(nameof(StartSso), new { repository = previousRepository, returnUrl });
    }

    /// <summary>A repository id from the address, or null when it is empty or malformed.</summary>
    private static string? CleanRepositoryId(string? value)
    {
        var id = value?.Trim();
        return string.IsNullOrEmpty(id) || id.Length > 200 || id.Any(char.IsControl) ? null : id;
    }

    private RedirectToActionResult RedirectToSsoDiagnostic(
        string reason,
        OAuthTransaction? transaction = null,
        string? repositoryId = null,
        string? tokenEndpoint = null)
    {
        _logger.LogWarning(
            "[SSO] Redirecting to diagnostic page. FailureReason={FailureReason}; Repository={Repository}.",
            reason,
            repositoryId ?? transaction?.RepositoryId ?? "(unknown)");
        return RedirectToAction("Diagnostic", new
        {
            reason,
            repositoryId = repositoryId ?? transaction?.RepositoryId,
            tokenEndpoint,
            callbackUrl = transaction?.RedirectUri,
        });
    }

    /// <summary>Displays actionable SSO/configuration failures without password fallback.</summary>
    [HttpGet("/Login/SsoDiagnostic")]
    public IActionResult Diagnostic(
        string reason,
        string? detail = null,
        string? repositoryId = null,
        string? tokenEndpoint = null,
        string? callbackUrl = null)
    {
        var opts = _options.CurrentValue;
        if (opts.AuthenticationMode != LaserficheAuthenticationMode.LfdsSso)
            return RedirectToAction("Index", "Login");
        return View("SsoDiagnostic", new SsoDiagnosticViewModel
        {
            Reason = reason,
            Detail = detail ?? DescribeSsoDiagnostic(reason),
            RepositoryId = repositoryId ?? opts.RepositoryId,
            TokenEndpoint = tokenEndpoint ?? opts.GetSsoTokenEndpoint(repositoryId ?? opts.RepositoryId),
            CallbackUrl = callbackUrl ?? opts.SsoCallbackUrl,
        });
    }

    private static string DescribeSsoDiagnostic(string reason) => reason switch
    {
        "oauth_correlation_cookie_missing" => "Dashboard did not receive the OAuth correlation cookie after LFDS returned. Check browser cookie policy, host mismatch, or IIS/app restart.",
        "oauth_correlation_cookie_invalid" => "Dashboard received the OAuth correlation cookie, but it was invalid or expired.",
        "oauth_state_mismatch" => "The OAuth state returned by LFDS did not match the protected Dashboard transaction.",
        "pkce_verifier_missing" => "The protected OAuth transaction did not contain the PKCE verifier required for token exchange.",
        "token_exchange_failed" => "LFDS returned to Dashboard, but Repository API rejected the authorization-code exchange.",
        "repository_mismatch" => "The repository changed during the LFDS authentication transaction.",
        "oauth_repository_missing" => "The protected OAuth transaction did not contain a repository identifier.",
        _ => "The LFDS OAuth transaction could not be completed.",
    };

    /// <summary>Redirects to the Login form with the SSO-failed flag set.</summary>
    private RedirectToActionResult FallBackToLoginForm(
        string reason,
        string? detail = null)
    {
        _logger.LogWarning(
            "[SSO] Falling back to Login. FailureReason={FailureReason}; Detail={Detail}.",
            reason,
            detail ?? "(none)");
        return RedirectToAction("Index", "Login", new { ssoFailed = true, ssoFailure = reason });
    }

    private static string StateForLog(string? state) =>
        string.IsNullOrWhiteSpace(state)
            ? "(missing)"
            : state.Length > 8 ? state[..8] + "…" : state;

    private static string BuildTokenEndpointForLog(LaserficheOptions opts, string repositoryId) =>
        opts.GetSsoTokenEndpoint(repositoryId);

    private static string DescribeSsoFailure(string? reason) => reason switch
    {
        "provider_error"        => "Laserfiche returned an authorization error.",
        "missing_code"          => "The callback did not contain an authorization code.",
        "missing_state"         => "The callback did not contain OAuth state.",
        "oauth_correlation_cookie_missing" => "Dashboard did not receive the OAuth correlation cookie after LFDS returned. Check browser cookie policy, host mismatch, or IIS/app restart.",
        "oauth_correlation_cookie_invalid" => "The OAuth correlation cookie could not be decrypted or has expired.",
        "oauth_state_mismatch"   => "The returned OAuth state did not match the protected Dashboard transaction.",
        "pkce_verifier_missing"  => "The protected OAuth transaction did not contain its PKCE verifier.",
        "oauth_repository_missing" => "The protected OAuth transaction did not identify a repository.",
        "repository_mismatch"   => "The active repository changed during authentication.",
        "token_exchange_failed" => "Repository API rejected the authorization-code exchange.",
        "callback_exception"    => "An unexpected error occurred during the OAuth callback.",
        _                       => "The OAuth callback could not be completed.",
    };

    /// <summary>Returns true when the URL is local to this application (anti-open-redirect).</summary>
    private bool IsLocalUrl(string? url) =>
        !string.IsNullOrEmpty(url) && Url.IsLocalUrl(url);

    /// <summary>
    /// Builds the Repository API authorization URL with all required PKCE parameters.
    /// <c>repositoryId</c> binds the LFDS sign-in to the repository open in the Web Client.
    /// </summary>
    private static string BuildAuthorizationUrl(
        LaserficheOptions opts,
        string            repositoryId,
        string            state,
        string            codeChallenge,
        string            redirectUri,
        bool              forceLogin = false)
    {
        var endpoint = opts.SsoAuthorizationEndpoint;

        var query = new StringBuilder();
        query.Append("repositoryId=");      query.Append(Uri.EscapeDataString(repositoryId));
        query.Append("&response_type=code");
        query.Append("&redirect_uri=");     query.Append(Uri.EscapeDataString(redirectUri));
        query.Append("&state=");            query.Append(Uri.EscapeDataString(state));
        query.Append("&code_challenge=");   query.Append(Uri.EscapeDataString(codeChallenge));
        query.Append("&code_challenge_method=S256");
        if (forceLogin)
            query.Append("&prompt=login");

        return $"{endpoint}?{query}";
    }

    // ── PKCE helpers ──────────────────────────────────────────────────────────

    /// <summary>Generates a cryptographically random base64url-encoded string.</summary>
    private static string GenerateCryptoRandomBase64Url(int byteCount)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Base64UrlEncode(bytes);
    }

    /// <summary>
    /// Computes the PKCE S256 code challenge from a code verifier:
    /// <c>BASE64URL(SHA-256(ASCII(code_verifier)))</c>.
    /// </summary>
    private static string ComputeS256Challenge(string codeVerifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64UrlEncode(hash);
    }

    /// <summary>Encodes bytes as a URL-safe base64 string without padding.</summary>
    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes)
               .TrimEnd('=')
               .Replace('+', '-')
               .Replace('/', '_');
}

public sealed class SsoDiagnosticViewModel
{
    public string Reason { get; init; } = string.Empty;
    public string? Detail { get; init; }
    public string RepositoryId { get; init; } = string.Empty;
    public string TokenEndpoint { get; init; } = string.Empty;
    public string CallbackUrl { get; init; } = string.Empty;
}

// ── View models ──────────────────────────────────────────────────────────────

/// <summary>View model passed to the Login view.</summary>
public sealed class LoginViewModel
{
    /// <summary>Repository name displayed on the login form.</summary>
    public string ActiveRepository { get; init; } = string.Empty;

    /// <summary>
    /// True for direct browser sessions that may choose the repository on the form.
    /// False for Desktop / Web Client launches where the repository is fixed.
    /// </summary>
    public bool AllowRepositoryInput { get; init; }

    /// <summary>Preserves the repository name the user entered after a failed attempt.</summary>
    public string SubmittedRepository { get; init; } = string.Empty;

    /// <summary>Error message shown below the form after a failed sign-in attempt.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Preserves the username the user entered on a failed attempt.</summary>
    public string SubmittedUsername { get; init; } = string.Empty;

    public LoginAccountType SelectedAccountType { get; init; }

    /// <summary>
    /// True when SSO is configured but the SSO flow failed and the user has been
    /// redirected back to the password form as a fallback.
    /// </summary>
    public bool SsoFailed { get; init; }

    public bool IsRepositoryPasswordMode { get; init; }
    public string? ReturnUrl { get; init; }

    /// <summary>True on <c>/Login/Password</c> (and when its form comes back with an error).</summary>
    public bool PasswordPage { get; init; }

    /// <summary>The repositories offered in the list; empty means a text box instead.</summary>
    public IReadOnlyList<string> Repositories { get; init; } = [];

    /// <summary>Sanitized reason for an unsuccessful SSO callback.</summary>
    public string? SsoFailureReason { get; init; }

    /// <summary>The remembered LFDS account: set, the page shows «مرحبًا بعودتك» instead of the form.</summary>
    public string? RememberedName { get; init; }

    public string? RememberedRepository { get; init; }

    /// <summary>The remembered account's Laserfiche session is still open: no password needed.</summary>
    public bool CanResume { get; init; }
}

/// <summary>Binds the login form POST payload.</summary>
public sealed class LoginInputModel
{
    /// <summary>Repository name for direct browser sessions.</summary>
    public string? Repository { get; set; }

    [EnumDataType(typeof(LoginAccountType), ErrorMessage = "Choose a valid account type.")]
    public LoginAccountType AccountType { get; set; }

    /// <summary>Laserfiche username. Required.</summary>
    [Required(ErrorMessage = "اكتب اسم المستخدم.")]
    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// Laserfiche password. Optional — blank passwords are valid Laserfiche accounts.
    /// Do NOT add [Required] here.
    /// </summary>
    public string? Password { get; set; }
    public string? ReturnUrl { get; set; }

    /// <summary>Posted by the form of <c>/Login/Password</c>.</summary>
    public bool PasswordPage { get; set; }

    /// <summary>The «الدخول بحساب LFDS» check box: an LFDS account, whatever the list says.</summary>
    public bool UseLfds { get; set; }

    /// <summary>Posted by the «مرحبًا بعودتك» card (the remembered account and its password only).</summary>
    public bool Remembered { get; set; }
}

/// <summary>Explicit account namespace; existing forms default to repository users.</summary>
public enum LoginAccountType
{
    Repository = 0,
    DirectoryServer = 1,
    Windows = 2,
}
