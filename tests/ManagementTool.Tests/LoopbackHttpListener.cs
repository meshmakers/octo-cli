using System.Net;

namespace ManagementTool.Tests;

/// <summary>Starts an <see cref="HttpListener" /> on a free loopback port for the HTTP stubs of the tests.</summary>
internal static class LoopbackHttpListener
{
    private const int Attempts = 20;
    private const int PortRange = 2000;

    /// <summary>
    ///     Starts a listener on a random port in <c>[firstPort, firstPort + 2000)</c>. A failed <c>Start()</c> disposes the
    ///     listener, so every attempt gets a new one; a taken port is retried up to 20 times and the last failure is
    ///     rethrown.
    /// </summary>
    public static (HttpListener Listener, string BaseUri) Start(int firstPort)
    {
        for (var attempt = 1;; attempt++)
        {
            var uri = $"http://127.0.0.1:{firstPort + Random.Shared.Next(0, PortRange)}/";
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
}
