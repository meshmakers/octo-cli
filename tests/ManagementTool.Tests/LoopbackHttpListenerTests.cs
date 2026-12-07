using System.Net;

namespace ManagementTool.Tests;

/// <summary>
///     The HTTP stubs of the tests start on a loopback port the operating system reports free, not on a fixed range that
///     another local process can hold as a whole; every port attempt uses a new listener.
/// </summary>
public sealed class LoopbackHttpListenerTests
{
    [Fact]
    public void Start_ManyListenersAtOnce_EachListensOnItsOwnLoopbackPort()
    {
        var started = new List<(HttpListener Listener, string BaseUri)>();
        try
        {
            for (var i = 0; i < 150; i++)
            {
                started.Add(LoopbackHttpListener.Start());
            }

            Assert.All(started, s => Assert.True(s.Listener.IsListening));
            Assert.Equal(started.Count, started.Select(s => s.BaseUri).Distinct().Count());
            Assert.All(started, s =>
            {
                var uri = new Uri(s.BaseUri);
                Assert.Equal("127.0.0.1", uri.Host);
                Assert.InRange(uri.Port, 1, 65535);
            });
        }
        finally
        {
            foreach (var (listener, _) in started)
            {
                listener.Close();
            }
        }
    }

    [Fact]
    public async Task Start_ReturnsAListenerThatServesTheReturnedBaseUri()
    {
        var (listener, baseUri) = LoopbackHttpListener.Start();
        try
        {
            var contextTask = listener.GetContextAsync();
            using var client = new HttpClient();
            var requestTask = client.GetAsync(baseUri + "probe", TestContext.Current.CancellationToken);

            var context = await contextTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal("/probe", context.Request.Url!.AbsolutePath);
            context.Response.StatusCode = 204;
            context.Response.Close();

            using var response = await requestTask;
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        finally
        {
            listener.Close();
        }
    }
}
