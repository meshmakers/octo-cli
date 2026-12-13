using System.Net;
using System.Text;

namespace ManagementTool.Tests;

/// <summary>A local GraphQL endpoint answering with queued bodies in order (then <c>{}</c> or the body of <see cref="RespondAlways" />) and recording requests.</summary>
internal sealed class GraphQlListener : IDisposable
{
    private readonly HttpListener _listener;
    private readonly Queue<(int Status, string Body)> _queued = new();
    private readonly List<string> _bodies = [];
    private readonly List<string> _paths = [];
    private readonly Lock _sync = new();
    private (int Status, string Body) _default = (200, "{}");

    public GraphQlListener()
    {
        (_listener, BaseUrl) = LoopbackHttpListener.Start();
        _ = Task.Run(ServeAsync);
    }

    public string BaseUrl { get; }

    public IReadOnlyList<string> Bodies
    {
        get
        {
            lock (_sync)
            {
                return _bodies.ToArray();
            }
        }
    }

    public IReadOnlyList<string> Paths
    {
        get
        {
            lock (_sync)
            {
                return _paths.ToArray();
            }
        }
    }

    public void RespondInOrder(params string[] bodies)
    {
        lock (_sync)
        {
            foreach (var body in bodies)
            {
                _queued.Enqueue((200, body));
            }
        }
    }

    /// <summary>AB#10950: answers the next requests with these HTTP statuses and bodies in order.</summary>
    public void RespondInOrder(params (int Status, string Body)[] answers)
    {
        lock (_sync)
        {
            foreach (var answer in answers)
            {
                _queued.Enqueue(answer);
            }
        }
    }

    /// <summary>The body every request gets once the queued ones are used up (default <c>{}</c>).</summary>
    public void RespondAlways(string body)
    {
        lock (_sync)
        {
            _default = (200, body);
        }
    }

    /// <summary>The status and body every request gets once the queued ones are used up.</summary>
    public void RespondAlways(int status, string body)
    {
        lock (_sync)
        {
            _default = (status, body);
        }
    }

    public void Dispose() => _listener.Abort();

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            (int Status, string Body) response;
            lock (_sync)
            {
                _bodies.Add(body);
                _paths.Add(context.Request.Url!.AbsolutePath);
                response = _queued.Count > 0 ? _queued.Dequeue() : _default;
            }

            var bytes = Encoding.UTF8.GetBytes(response.Body);
            context.Response.StatusCode = response.Status;
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
    }
}
