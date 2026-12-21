using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;

namespace SpaceBattle.Server;

internal static class BearerSession
{
    internal static PlayerSession Read(HttpRequest request, ISessionAccess access)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) ||
            !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(header.Parameter))
            throw new UnauthorizedAccessException("A bearer token is required.");
        return access.Authenticate(header.Parameter);
    }
}
