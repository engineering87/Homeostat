using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Homeostat.Http;

/// <summary>Handlers shared by the clients that deliver notifications.</summary>
internal static class HomeostatHttpHandlers
{
    /// <summary>
    /// A redirect is not a delivery: followed, it would turn the POST into a GET without a body (answered 2xx, so the
    /// event would count as delivered) and send custom secret headers to another host. It fails like any non-2xx
    /// answer. Applied to the primary handler after everything the application configures, so also to a handler that
    /// it sets after <c>AddHomeostat</c> (a proxy, a certificate).
    /// </summary>
    public static IHttpClientBuilder WithoutRedirects(this IHttpClientBuilder builder)
    {
        builder.Services.PostConfigure<HttpClientFactoryOptions>(builder.Name, o => o.HttpMessageHandlerBuilderActions.Add(b =>
        {
            // Only when needed: a handler the application reuses has already sent requests, and can no longer be changed.
            switch (b.PrimaryHandler)
            {
                case SocketsHttpHandler { AllowAutoRedirect: true } sockets:
                    sockets.AllowAutoRedirect = false;
                    break;
                case HttpClientHandler { AllowAutoRedirect: true } client:
                    client.AllowAutoRedirect = false;
                    break;
            }
        }));
        return builder;
    }
}
