using ModHostingMcp.Server;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ServerBootstrapTests
{
    [Fact]
    public void ModDbHandler_KeepsNoCookieJarAndFollowsNoRedirects()
    {
        // The session adds the freeman cookie itself, only for the base host. A cookie jar would store any
        // Set-Cookie from ModDB and send it on every later request, public reads included.
        using var handler = ServerBootstrap.CreateModDbHandler();

        Assert.False(handler.UseCookies);
        Assert.False(handler.AllowAutoRedirect);
    }
}
