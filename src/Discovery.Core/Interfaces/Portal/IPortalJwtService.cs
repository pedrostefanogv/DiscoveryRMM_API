using System.Security.Claims;
using Discovery.Core.Entities.Portal;

namespace Discovery.Core.Interfaces.Portal;

public interface IPortalJwtService
{
    string GeneratePortalAccessToken(ClientUser user, ClientUserSession session, Guid? agentId = null);

    (byte[] tokenBytes, string tokenBase64, string tokenHash) GenerateRefreshToken();

    ClaimsPrincipal? ValidatePortalToken(string token);

    string ComputeTokenHash(string token);
}
