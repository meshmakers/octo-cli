using System.Net;

namespace ManagementTool.Tests;

/// <summary>
///     The HTTP stubs of the tests start on a free loopback port even when the port they draw first is taken: every port
///     attempt uses a new listener and a taken port is retried.
/// </summary>
public sealed class LoopbackHttpListenerTests
{
    private const int FirstPort = 37000;

    [Fact]
    public void Start_PortAlreadyTakenByAnotherListener_StartsOnAnotherPort()
    {
        var started = new List<(HttpListener Listener, string BaseUri)>();
        try
        {
            for (var i = 0; i < 150; i++)
            {
                started.Add(LoopbackHttpListener.Start(FirstPort));
            }

            Assert.All(started, s => Assert.True(s.Listener.IsListening));
            Assert.Equal(started.Count, started.Select(s => s.BaseUri).Distinct().Count());
            Assert.All(started, s =>
            {
                var port = new Uri(s.BaseUri).Port;
                Assert.InRange(port, FirstPort, FirstPort + 1999);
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
        var (listener, baseUri) = LoopbackHttpListener.Start(FirstPort);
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
