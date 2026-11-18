using System.Security.Claims;
using System.Text.Json;
using LFPortal.Domain.Exceptions;
using LFPortal.Infrastructure.Options;
using LFPortal.Web.Authentication;
using LFPortal.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace LFPortal.Web.Tests;

/// <summary>
/// The second way in: <c>/Login/Password</c>, a username / password page next to LFDS SSO.
/// </summary>
public sealed partial class LoginControllerSsoDormantTests
{
    private sealed class FixedRepositories(params string[] ids) : ISignInRepositories
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(ids);
    }

    private static LaserficheOptions SsoOptionsWithDemo()
    {
        var options = SsoOptions();
        options.RepositoryId = "demo";
        return options;
    }

    private static (LoginController ctrl, SpyAuthService auth) PasswordPage(bool directBrowser = true)
    {
        var (ctrl, auth, _) = Build(SsoOptionsWithDemo(), directBrowser, new FixedRepositories("Demo", "isb"));
        return (ctrl, auth);
    }

    private static LoginInputModel PasswordForm(string repository, string username = "amir") => new()
    {
        PasswordPage = true,
        Repository = repository,
        Username = username,
        Password = "secret",
        AccountType = LoginAccountType.DirectoryServer,
    };

    [Fact]
    public async Task PasswordPage_Get_OffersTheRepositoriesWithTheConfiguredOneAndLfdsUnticked()
    {
        var (ctrl, _) = PasswordPage();
        var result = await ctrl.Password();

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        var model = Assert.IsType<LoginViewModel>(view.Model);
        Assert.True(model.PasswordPage);
        Assert.True(model.AllowRepositoryInput);
        Assert.Equal(["Demo", "isb"], model.Repositories);
        Assert.Equal("Demo", model.SubmittedRepository);
        Assert.Equal(LoginAccountType.Repository, model.SelectedAccountType);
        Assert.Null(model.RememberedName);
        Assert.False(model.SsoFailed);
    }

    // ── «الدخول بحساب LFDS» and «مرحبًا بعودتك» ──────────────────────────────

    private static LoginInputModel LfdsBox(string repository, string username = "amir") => new()
    {
        PasswordPage = true,
        Repository = repository,
        Username = username,
        Password = "secret",
        AccountType = LoginAccountType.Repository, // the hidden list still posts its value
        UseLfds = true,
    };

    [Fact]
    public async Task PasswordPage_Post_TheLfdsBox_SignsInAsLfdsAndRemembersTheAccount()
    {
        var (ctrl, auth) = PasswordPage();
        Assert.IsType<RedirectToActionResult>(await ctrl.Index(LfdsBox("Demo", "Eyas_Arqam"), CancellationToken.None));

        Assert.Equal("Eyas_Arqam@LFDS", auth.LastLoginUsername);
        var cookies = ctrl.Response.Headers.SetCookie.ToString();
        Assert.Contains(LoginController.RememberedLfdsCookie + "=Demo%7CEyas_Arqam", cookies);
        Assert.Contains(LoginController.PasswordPageCookie + "=password", cookies);
    }

    [Fact]
    public async Task PasswordPage_Post_ARepositoryAccount_ForgetsTheRememberedAccount()
    {
        var (ctrl, auth) = PasswordPage();
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=Demo|amir";
        var form = PasswordForm("Demo", "ADMIN");
        form.AccountType = LoginAccountType.Repository;
        Assert.IsType<RedirectToActionResult>(await ctrl.Index(form, CancellationToken.None));

        Assert.Equal("ADMIN", auth.LastLoginUsername);
        Assert.Contains(LoginController.RememberedLfdsCookie + "=;", ctrl.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task PasswordPage_Post_TheLfdsBoxWithAWrongPassword_RemembersNothingAndStaysTicked()
    {
        var (ctrl, auth) = PasswordPage();
        auth.TryAuthenticateResult = false;
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(
            await ctrl.Index(LfdsBox("Demo"), CancellationToken.None)).Model);

        Assert.Equal(LoginAccountType.DirectoryServer, model.SelectedAccountType);
        Assert.DoesNotContain(LoginController.RememberedLfdsCookie, ctrl.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task PasswordPage_Get_ARememberedAccount_ShowsWelcomeBack()
    {
        var (ctrl, _) = PasswordPage();
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=Demo%7CEyas_Arqam";
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(await ctrl.Password()).Model);

        Assert.Equal("Eyas_Arqam", model.RememberedName);
        Assert.Equal("Demo", model.RememberedRepository);
    }

    private static LoginInputModel CardForm(string password = "secret") => new()
    {
        PasswordPage = true,
        Remembered = true,
        UseLfds = true,
        Repository = "Demo",
        Username = "AMIR",
        Password = password,
    };

    [Fact]
    public async Task WelcomeBack_Post_SignsInAsTheRememberedAccountWithItsPassword()
    {
        // Whatever LFDS session the browser has open (e.g. admin), the card signs in as AMIR.
        var (ctrl, auth) = PasswordPage();
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=Demo%7CAMIR";
        Assert.IsType<RedirectToActionResult>(await ctrl.Index(CardForm(), CancellationToken.None));

        Assert.Equal("AMIR@LFDS", auth.LastLoginUsername);
        Assert.Equal("Demo", auth.LastLoginRepository);
        Assert.Contains(LoginController.RememberedLfdsCookie + "=Demo%7CAMIR", ctrl.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task WelcomeBack_Post_AWrongPassword_ComesBackToTheCard()
    {
        var (ctrl, auth) = PasswordPage();
        auth.TryAuthenticateResult = false;
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(
            await ctrl.Index(CardForm("bad"), CancellationToken.None)).Model);

        Assert.Equal("AMIR", model.RememberedName);
        Assert.Equal("Demo", model.RememberedRepository);
        Assert.Equal("اسم المستخدم أو كلمة المرور غير صحيحة.", model.ErrorMessage);
    }

    // ── Signing out keeps the remembered account's Laserfiche session ─────────

    private static void SignedInWithPassword(LoginController ctrl, string name = "AMIR@LFDS", string repo = "Demo")
    {
        ctrl.HttpContext.Session.SetString("ActiveRepositoryId", repo);
        ctrl.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, name),
            new Claim(ClaimTypes.AuthenticationMethod, DashboardAuthenticationDefaults.PasswordAuthenticationMethod),
        ], DashboardAuthenticationDefaults.Scheme));
    }

    [Fact]
    public async Task SignOut_TheRememberedAccount_KeepsItsLaserficheSession()
    {
        var (ctrl, auth) = PasswordPage();
        SignedInWithPassword(ctrl);
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=Demo%7CAMIR";

        var redirect = Assert.IsType<RedirectToActionResult>(await ctrl.SignOut(CancellationToken.None));

        Assert.Equal(nameof(LoginController.Password), redirect.ActionName);
        Assert.False(auth.InvalidateCurrentSessionCalled);
        Assert.Equal("AMIR@LFDS", ctrl.HttpContext.Session.GetString(LoginController.SessionKeyKeptUser));
        Assert.Equal("Demo", ctrl.HttpContext.Session.GetString(LoginController.SessionKeyKeptRepository));
        Assert.Null(ctrl.HttpContext.Session.GetString("AuthenticatedRepositoryId"));
    }

    [Theory]
    [InlineData("Demo%7Comer")]  // another account is remembered
    [InlineData("isb%7CAMIR")]   // the same account in another repository
    [InlineData(null)]           // nothing is remembered
    public async Task SignOut_AnyOtherAccount_EndsTheSessionAsBefore(string? cookie)
    {
        var (ctrl, auth) = PasswordPage();
        SignedInWithPassword(ctrl);
        if (cookie is not null)
            ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=" + cookie;

        await ctrl.SignOut(CancellationToken.None);

        Assert.True(auth.InvalidateCurrentSessionCalled);
        Assert.Null(ctrl.HttpContext.Session.GetString(LoginController.SessionKeyKeptUser));
    }

    private static (LoginController ctrl, SpyAuthService auth) KeptSession(bool tokenStillThere)
    {
        var (ctrl, auth) = PasswordPage();
        auth.HasCachedToken = tokenStillThere;
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=Demo%7CAMIR";
        ctrl.HttpContext.Session.SetString(LoginController.SessionKeyKeptUser, "AMIR@LFDS");
        ctrl.HttpContext.Session.SetString(LoginController.SessionKeyKeptRepository, "Demo");
        return (ctrl, auth);
    }

    [Fact]
    public async Task WelcomeBack_Get_WhileTheSessionIsOpen_NeedsNoPassword()
    {
        var (ctrl, auth) = KeptSession(tokenStillThere: true);
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(await ctrl.Password()).Model);

        Assert.True(model.CanResume);
        Assert.Equal("AMIR", model.RememberedName);
        Assert.Null(model.ErrorMessage);
        Assert.Equal("Demo", auth.LastCachedTokenRepository);
    }

    [Fact]
    public async Task WelcomeBack_Get_WhenTheSessionTimeIsUp_SaysSoAndAsksForThePassword()
    {
        var (ctrl, auth) = KeptSession(tokenStillThere: false);
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(await ctrl.Password()).Model);

        Assert.False(model.CanResume);
        Assert.Equal("AMIR", model.RememberedName);
        Assert.StartsWith("انتهت الجلسة", model.ErrorMessage);
        Assert.True(auth.InvalidateCurrentSessionCalled);
        Assert.Null(ctrl.HttpContext.Session.GetString(LoginController.SessionKeyKeptUser));
    }

    [Fact]
    public async Task Resume_WhileTheSessionIsOpen_SignsBackInWithoutAPassword()
    {
        var (ctrl, auth) = KeptSession(tokenStillThere: true);
        var result = await ctrl.Resume(returnUrl: "/DynamicDashboard", CancellationToken.None);

        Assert.Equal("/DynamicDashboard", Assert.IsType<LocalRedirectResult>(result).Url);
        Assert.Equal(0, auth.TryAuthenticateCallCount);
        Assert.Equal("Demo", ctrl.HttpContext.Session.GetString("AuthenticatedRepositoryId"));
        Assert.Null(ctrl.HttpContext.Session.GetString(LoginController.SessionKeyKeptUser));
    }

    [Fact]
    public async Task Resume_AfterTheSessionEnded_GoesBackToThePasswordCard()
    {
        var (ctrl, _) = KeptSession(tokenStillThere: false);
        var redirect = Assert.IsType<RedirectToActionResult>(await ctrl.Resume(null, CancellationToken.None));

        Assert.Equal(nameof(LoginController.Password), redirect.ActionName);
        Assert.Equal("true", redirect.RouteValues?["sessionExpired"]);
        Assert.Null(ctrl.HttpContext.Session.GetString("AuthenticatedRepositoryId"));
    }

    [Fact]
    public async Task Resume_ForAnotherRememberedAccount_IsRefused()
    {
        // The kept session is AMIR's; a browser now remembering omer cannot use it.
        var (ctrl, _) = KeptSession(tokenStillThere: true);
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=Demo%7Comer";
        Assert.IsType<RedirectToActionResult>(await ctrl.Resume(null, CancellationToken.None));
        Assert.Null(ctrl.HttpContext.Session.GetString("AuthenticatedRepositoryId"));
    }

    [Fact]
    public async Task WelcomeBack_AnotherAccount_EndsTheKeptSession()
    {
        var (ctrl, auth) = KeptSession(tokenStillThere: true);
        await ctrl.Password(other: true);
        Assert.True(auth.InvalidateCurrentSessionCalled);
        Assert.Null(ctrl.HttpContext.Session.GetString(LoginController.SessionKeyKeptUser));
    }

    [Fact]
    public async Task WelcomeBack_Get_AfterTheSessionEnded_SaysSoOnTheCard()
    {
        var (ctrl, _) = PasswordPage();
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=Demo%7CAMIR";
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(
            await ctrl.Password(sessionExpired: "true")).Model);

        Assert.Equal("AMIR", model.RememberedName);
        Assert.StartsWith("انتهت الجلسة", model.ErrorMessage);
    }

    [Fact]
    public async Task PasswordPage_Get_AnotherAccount_ForgetsTheRememberedOneAndShowsTheForm()
    {
        var (ctrl, _) = PasswordPage();
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=Demo%7Camir";
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(await ctrl.Password(other: true)).Model);

        Assert.Null(model.RememberedName);
        Assert.Contains(LoginController.RememberedLfdsCookie + "=;", ctrl.Response.Headers.SetCookie.ToString());
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("Demo%7C")]
    [InlineData("%7Camir")]
    [InlineData("a%7Cb%7Cc")]
    public async Task PasswordPage_Get_ABrokenRememberedCookie_ShowsTheForm(string cookie)
    {
        var (ctrl, _) = PasswordPage();
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=" + cookie;
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(await ctrl.Password()).Model);
        Assert.Null(model.RememberedName);
    }

    [Fact]
    public async Task PasswordPage_Get_WithoutSso_IgnoresTheRememberedAccount()
    {
        var (ctrl, _, _) = Build(signInRepositories: new FixedRepositories("Demo"));
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=Demo%7Camir";
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(await ctrl.Password()).Model);
        Assert.Null(model.RememberedName);
    }

    [Fact]
    public async Task Sso_Callback_AWebAccessSignIn_KeepsTheRememberedAccount()
    {
        // Opening the dashboard from Web Access as another user works as before and does not
        // make the browser forget the card's account.
        var (ctrl, _, _) = Build(SsoOptions(), directBrowser: false);
        await ctrl.StartSso(returnUrl: "/Dashboard", cancellationToken: default, repository: "TestRepo");
        var state = ctrl.HttpContext.Session.GetString("OAuth_PendingState");
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.RememberedLfdsCookie + "=TestRepo%7Camir";

        await ctrl.Callback(code: "valid-code", state: state, cancellationToken: default);

        Assert.DoesNotContain(LoginController.RememberedLfdsCookie, ctrl.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task PasswordPage_Get_KeepsOnlyALocalReturnUrl()
    {
        var (ctrl, _) = PasswordPage();
        var local = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(
            await ctrl.Password(returnUrl: "/DynamicDashboard")).Model);
        var foreign = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(
            await ctrl.Password(returnUrl: "https://elsewhere.test/")).Model);
        Assert.Equal("/DynamicDashboard", local.ReturnUrl);
        Assert.Null(foreign.ReturnUrl);
    }

    [Fact]
    public async Task PasswordPage_Get_WithoutTheServerList_FallsBackToATextBox()
    {
        var (ctrl, _, _) = Build(SsoOptionsWithDemo(), signInRepositories: new FixedRepositories());
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(await ctrl.Password()).Model);
        Assert.Empty(model.Repositories);
        Assert.Equal("TestRepo", model.SubmittedRepository);
    }

    [Fact]
    public async Task Login_Get_WithSso_StillStartsSsoForEveryoneElse()
    {
        var (ctrl, _) = PasswordPage();
        var redirect = Assert.IsType<RedirectToActionResult>(await ctrl.Index(cancellationToken: default));
        Assert.Equal("StartSso", redirect.ActionName);
    }

    [Fact]
    public async Task Login_Get_ABrowserThatSignedInWithAPassword_ComesBackToThePasswordPage()
    {
        var (ctrl, _) = PasswordPage();
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.PasswordPageCookie + "=password";
        var redirect = Assert.IsType<RedirectToActionResult>(
            await ctrl.Index(returnUrl: "/DynamicDashboard", cancellationToken: default));
        Assert.Equal(nameof(LoginController.Password), redirect.ActionName);
        Assert.Equal("/DynamicDashboard", redirect.RouteValues?["returnUrl"]);
    }

    [Theory]
    [InlineData(false, "/DynamicDashboard")]          // the session came from the Web Client
    [InlineData(true, "/Dashboard?source=webclient")] // a new Web Client launch
    public async Task Login_Get_WebClientLaunchesKeepSso_EvenWithThePasswordMark(bool directBrowser, string returnUrl)
    {
        var (ctrl, _) = PasswordPage(directBrowser);
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.PasswordPageCookie + "=password";
        var redirect = Assert.IsType<RedirectToActionResult>(
            await ctrl.Index(returnUrl: returnUrl, cancellationToken: default));
        Assert.Equal("StartSso", redirect.ActionName);
    }

    [Fact]
    public async Task PasswordPage_Post_AnAccountThatIsNotInTheRepository_IsToldItHasNoAccess()
    {
        var (ctrl, auth) = PasswordPage();
        auth.LoginException = new LaserficheException("Access denied. [9013]", 403);

        var view = Assert.IsType<ViewResult>(await ctrl.Index(PasswordForm("isb"), CancellationToken.None));
        var model = Assert.IsType<LoginViewModel>(view.Model);
        Assert.Equal("الحساب amir ليست له صلاحية على مستودع isb. " +
                     "اختر مستودعًا آخر أو اطلب الصلاحية من مسؤول النظام.", model.ErrorMessage);
        Assert.True(model.PasswordPage);
        Assert.Equal(["Demo", "isb"], model.Repositories);
        Assert.Equal("isb", model.SubmittedRepository);
        Assert.Equal("amir@LFDS", auth.LastLoginUsername);
    }

    [Fact]
    public async Task PasswordPage_Post_AWrongPassword_SaysSoPlainly()
    {
        var (ctrl, auth) = PasswordPage();
        auth.TryAuthenticateResult = false;
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(
            await ctrl.Index(PasswordForm("Demo"), CancellationToken.None)).Model);
        Assert.Equal("اسم المستخدم أو كلمة المرور غير صحيحة.", model.ErrorMessage);
        Assert.DoesNotContain(LoginController.PasswordPageCookie, ctrl.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task PasswordPage_Post_ARepositoryOutsideTheList_IsNeverTried()
    {
        var (ctrl, auth) = PasswordPage();
        var model = Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(
            await ctrl.Index(PasswordForm("other"), CancellationToken.None)).Model);
        Assert.Equal("اختر مستودعًا من القائمة.", model.ErrorMessage);
        Assert.Equal(0, auth.TryAuthenticateCallCount);
    }

    [Fact]
    public async Task PasswordPage_Post_Success_SignsInToTheListedRepositoryAndRemembersThePage()
    {
        // Even a browser that came from the Web Client before may pick the repository here.
        var (ctrl, auth) = PasswordPage(directBrowser: false);
        var result = await ctrl.Index(PasswordForm("ISB"), CancellationToken.None);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("isb", auth.LastLoginRepository);
        // The token is cached under the key the next requests use: the session's repository.
        Assert.Equal("isb", auth.LastLoginKey);
        Assert.Equal("isb", ctrl.HttpContext.Session.GetString("AuthenticatedRepositoryId"));
        Assert.Null(ctrl.HttpContext.Session.GetString("ActiveRepositorySource"));
        var cookies = ctrl.Response.Headers.SetCookie.ToString();
        Assert.Contains(LoginController.PasswordPageCookie + "=password", cookies);
        Assert.Contains("httponly", cookies, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SignOut_APasswordSignIn_GoesBackToThePasswordPageNotLfds()
    {
        var (ctrl, _) = PasswordPage();
        ctrl.HttpContext.Session.SetString("ActiveRepositoryId", "Demo");
        ctrl.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "amir@LFDS"),
            new Claim(ClaimTypes.AuthenticationMethod, DashboardAuthenticationDefaults.PasswordAuthenticationMethod),
        ], DashboardAuthenticationDefaults.Scheme));

        var redirect = Assert.IsType<RedirectToActionResult>(await ctrl.SignOut(CancellationToken.None));
        Assert.Equal(nameof(LoginController.Password), redirect.ActionName);
    }

    [Fact]
    public async Task SignOut_AnLfdsSignIn_StillStartsSso()
    {
        var (ctrl, _) = PasswordPage();
        ctrl.HttpContext.Session.SetString("ActiveRepositoryId", "Demo");
        ctrl.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.AuthenticationMethod, DashboardAuthenticationDefaults.LfdsAuthenticationMethod),
        ], DashboardAuthenticationDefaults.Scheme));

        var redirect = Assert.IsType<RedirectToActionResult>(await ctrl.SignOut(CancellationToken.None));
        Assert.Equal("StartSso", redirect.ActionName);
    }

    [Fact]
    public async Task Sso_Callback_Success_ForgetsThePasswordPage()
    {
        var (ctrl, _, _) = Build(SsoOptions(), directBrowser: false);
        await ctrl.StartSso(returnUrl: "/Dashboard", cancellationToken: default, repository: "TestRepo");
        var state = ctrl.HttpContext.Session.GetString("OAuth_PendingState");
        ctrl.HttpContext.Request.Headers.Cookie = LoginController.PasswordPageCookie + "=password";

        await ctrl.Callback(code: "valid-code", state: state, cancellationToken: default);

        Assert.Contains(LoginController.PasswordPageCookie + "=;",
            ctrl.Response.Headers.SetCookie.ToString());
    }

    [Theory]
    [InlineData("amir@LFDS", "isb", "الحساب amir ليست له صلاحية على مستودع isb.")]
    [InlineData(" ADMIN ", "Demo", "الحساب ADMIN ليست له صلاحية على مستودع Demo.")]
    public void NoAccessToRepository_NamesTheAccountAsTyped(string username, string repository, string start)
    {
        Assert.StartsWith(start, LoginController.NoAccessToRepository(username, repository));
    }

    [Fact]
    public void SignOutButton_ShowsOnlyForAPasswordSignIn()
    {
        static ClaimsPrincipal SignedIn(string method, string? name = null)
        {
            var claims = new List<Claim> { new(ClaimTypes.AuthenticationMethod, method) };
            if (name is not null) claims.Add(new Claim(ClaimTypes.Name, name));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, DashboardAuthenticationDefaults.Scheme));
        }

        var password = SignedIn(DashboardAuthenticationDefaults.PasswordAuthenticationMethod, "omer@LFDS");
        Assert.True(SignOutButton.Shows(password));
        Assert.Equal("omer", SignOutButton.Name(password));
        Assert.False(SignOutButton.Shows(SignedIn(DashboardAuthenticationDefaults.LfdsAuthenticationMethod)));
        Assert.False(SignOutButton.Shows(new ClaimsPrincipal(new ClaimsIdentity())));
        Assert.False(SignOutButton.Shows(null));
    }

    [Fact]
    public void SignInRepositories_ReadsTheIdsOfTheServerList()
    {
        var json = JsonDocument.Parse("""
            {"value":[{"id":"Demo","name":"Demo"},{"id":"isb"},{"id":"ISB"},{"id":""},{"name":"no id"}]}
            """);
        Assert.Equal(["Demo", "isb"], SignInRepositories.Read(json));
        Assert.Empty(SignInRepositories.Read(JsonDocument.Parse("""{"error":"x"}""")));
    }

    [Theory]
    [InlineData("https://lf.test", "/LFRepositoryAPI", "https://lf.test/LFRepositoryAPI/v2/Repositories")]
    [InlineData("https://lf.test/LFRepositoryAPI/", "/LFRepositoryAPI", "https://lf.test/LFRepositoryAPI/v2/Repositories")]
    [InlineData("", "/LFRepositoryAPI", null)]
    public void SignInRepositories_AsksTheRepositoryApiNextToAuthorize(string server, string basePath, string? expected)
    {
        var options = new LaserficheOptions { ServerUrl = server, ApiBasePath = basePath };
        Assert.Equal(expected, SignInRepositories.RepositoriesUrl(options));
    }
}
