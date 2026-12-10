using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public sealed class WorkspaceIdentityMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IDataProtector _protector;
    private readonly IUserWorkspaceManager _workspaceManager;
    private readonly WorkspaceOptions _workspaceOptions;
    private readonly ILogger<WorkspaceIdentityMiddleware> _logger;

    public WorkspaceIdentityMiddleware(
        RequestDelegate next,
        IDataProtectionProvider dataProtectionProvider,
        IUserWorkspaceManager workspaceManager,
        IOptions<WorkspaceOptions> workspaceOptions,
        ILogger<WorkspaceIdentityMiddleware> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _protector = dataProtectionProvider.CreateProtector(WorkspaceClaims.WorkspaceCookieProtectorPurpose);
        _workspaceManager = workspaceManager ?? throw new ArgumentNullException(nameof(workspaceManager));
        _workspaceOptions = workspaceOptions?.Value ?? throw new ArgumentNullException(nameof(workspaceOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.User.Identity?.IsAuthenticated == true)
        {
            var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!string.IsNullOrWhiteSpace(userId))
            {
                var workspaceKey = WorkspaceKey.ForUser(userId);
                AttachWorkspaceIdentity(context, workspaceKey, cookiesUnavailable: false);
                TouchIfPresent(workspaceKey);
            }
        }
        else
        {
            var guestKey = WorkspaceCookieHelper.TryReadGuestKey(context, _protector, _logger);
            var cookiesUnavailable = false;

            if (guestKey is null)
            {
                guestKey = WorkspaceKey.CreateGuest();

                if (context.Request.Path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase))
                {
                    cookiesUnavailable = true;
                }

                if (!context.Response.HasStarted && !context.WebSockets.IsWebSocketRequest)
                {
                    WorkspaceCookieHelper.AppendGuestCookie(
                        context,
                        _protector,
                        guestKey,
                        _workspaceOptions.CookieLifetime);
                }
            }

            AttachWorkspaceIdentity(context, guestKey, cookiesUnavailable);
            TouchIfPresent(guestKey);
        }

        await _next(context).ConfigureAwait(false);
    }

    private static void AttachWorkspaceIdentity(
        HttpContext context,
        string workspaceKey,
        bool cookiesUnavailable)
    {
        if (context.User.HasClaim(c => c.Type == WorkspaceClaims.WorkspaceKey))
        {
            return;
        }

        var claims = new List<Claim>(2)
        {
            new(WorkspaceClaims.WorkspaceKey, workspaceKey)
        };

        if (cookiesUnavailable)
        {
            claims.Add(new Claim(WorkspaceClaims.CookiesUnavailable, "true"));
        }

        // Passing no authenticationType keeps IsAuthenticated == false for guests
        // while still flowing workspace claims into Blazor's ServerAuthenticationStateProvider.
        context.User.AddIdentity(new ClaimsIdentity(claims));
    }

    private void TouchIfPresent(string workspaceKey)
    {
        if (_workspaceManager.TryGet(workspaceKey, out var workspace))
        {
            workspace?.Touch();
        }
    }
}
