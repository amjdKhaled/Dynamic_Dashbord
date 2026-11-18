using System.Security.Claims;

namespace LFPortal.Web.Authentication;

/// <summary>
/// The header's «تسجيل الخروج» button. A username / password sign-in (the <c>/Login/Password</c>
/// page) gets one, and so does an LFDS sign-in started from that page's «مرحبًا بعودتك» card;
/// a Web Client (LFDS) sign-in keeps the header as before.
/// </summary>
public static class SignOutButton
{
    /// <summary>True for a password sign-in or a remembered LFDS account's sign-in.</summary>
    public static bool Shows(ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true &&
        (user.FindFirstValue(ClaimTypes.AuthenticationMethod) ==
             DashboardAuthenticationDefaults.PasswordAuthenticationMethod ||
         !string.IsNullOrWhiteSpace(user.FindFirstValue(DashboardAuthenticationDefaults.RememberedLfdsClaimType)));

    /// <summary>The account name as the portal knows it (without <c>@LFDS</c>).</summary>
    public static string Name(ClaimsPrincipal? user) =>
        PortalAccountName.FromSignIn(user?.Identity?.Name) ??
        user?.FindFirstValue(DashboardAuthenticationDefaults.RememberedLfdsClaimType) ?? "";
}
