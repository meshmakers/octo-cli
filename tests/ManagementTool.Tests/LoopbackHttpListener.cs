using System.Net;
using System.Net.Sockets;

namespace ManagementTool.Tests;

/// <summary>Starts an <see cref="HttpListener" /> on a free loopback port for the HTTP stubs of the tests.</summary>
internal static class LoopbackHttpListener
{
    private const int Attempts = 20;

    /// <summary>
    ///     Starts a listener on a loopback port the operating system reports free at that moment (a socket bound to port 0),
    ///     not on a fixed port range: a fixed range can be taken as a whole by another local process (ports
    ///     37000-38999 held on a workstation). Between the probe and <c>Start()</c> another process can take the port, so a
    ///     failed <c>Start()</c> disposes the listener and the next attempt probes a new port, up to 20 times; the last
    ///     failure is rethrown.
    /// </summary>
    public static (HttpListener Listener, string BaseUri) Start()
    {
        for (var attempt = 1;; attempt++)
        {
            var uri = $"http://127.0.0.1:{FreeLoopbackPort()}/";
            var listener = new HttpListener();
            listener.Prefixes.Add(uri);
            try
            {
                listener.Start();
                return (listener, uri);
            }
            catch (HttpListenerException) when (attempt < Attempts)
            {
                listener.Close();
            }
        }
    }

    private static int FreeLoopbackPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }
}
