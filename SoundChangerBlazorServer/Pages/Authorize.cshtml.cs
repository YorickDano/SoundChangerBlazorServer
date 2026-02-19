using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using System.Security.Claims;

namespace SoundChangerBlazorServer.Pages
{
    public class AuthorizeModel : PageModel
    {
        public async Task<IActionResult> OnGetAsync()
        {
            if (HttpContext.Request.Cookies.TryGetValue("AnonymousId", out string? userId))
            {
                var claims = new ClaimsIdentity([
                    new Claim("AnonymousId", userId)
                ], "ApplicationCookie", ClaimsIdentity.DefaultNameClaimType, ClaimsIdentity.DefaultRoleClaimType);
                var user = new ClaimsPrincipal(claims);
                await HttpContext.SignInAsync("Cookies", user);
            }

            return Redirect("/");
        }
    }
}
