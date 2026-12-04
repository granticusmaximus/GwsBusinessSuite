namespace GwsBusinessSuite.Web.Security;

// Client portal and staff sessions use separate cookies and authentication schemes.
public static class ClientPortalAuthenticationDefaults
{
    public const string Scheme = "GwsClientPortal";
    public const string ContactIdClaim = "gws-client-portal:contact-id";
}
