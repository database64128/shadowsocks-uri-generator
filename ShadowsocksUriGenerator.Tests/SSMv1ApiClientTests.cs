using System.Net;
using System.Text;
using ShadowsocksUriGenerator.SSMv1;

namespace ShadowsocksUriGenerator.Tests;

public class SSMv1ApiClientTests
{
    [Test]
    public async Task NonJsonErrorResponseFallsBackToHttpStatus()
    {
        using var client = new HttpClient(new ErrorHandler(HttpStatusCode.BadGateway, "<html>bad gateway</html>", "text/html"));
        var api = new SSMv1ApiClient(client, new Uri("http://ssm.test"));
        SSMv1ApiException? thrown = null;
        try
        {
            await api.AddUserAsync(new SSMv1UserInfo { Username = "alice", UserPSK = "psk" });
        }
        catch (SSMv1ApiException ex)
        {
            thrown = ex;
        }
        await Assert.That(thrown).IsNotNull();
        await Assert.That(thrown!.Message).Contains("502");
        await Assert.That(thrown.Message).Contains("Bad Gateway");
    }

    private sealed class ErrorHandler(HttpStatusCode status, string body, string mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType),
            };
            return Task.FromResult(response);
        }
    }
}
