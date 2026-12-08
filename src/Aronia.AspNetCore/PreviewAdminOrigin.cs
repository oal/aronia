using Microsoft.AspNetCore.Http;

namespace Aronia.AspNetCore;

/// <summary>
/// The origin this host serves its admin at, for the preview handshake (docs/spec/07-frontend.md#preview): the preview
/// check (<c>GET /api/query/v1/preview</c>) answers it as <c>adminOrigin</c>, and a front end's preview route keeps the
/// admin's origin a preview link names only when it is this one, so the visual-editing overlay talks to this origin and
/// no other. Registered by the admin (<c>AddAdmin()</c>); without one the answer's <c>adminOrigin</c> is null.
/// </summary>
public interface IPreviewAdminOrigin
{
    /// <summary>The admin's origin (<c>https://cms.example.com</c>), or null when there is none to name.</summary>
    string? Of(HttpContext context);
}
