using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.KnowledgeMcp;

/// <summary>
///     The stdio side of <c>ServeKnowledgeMcp</c>: reads one JSON-RPC message per line from the session, checks it with
///     the <see cref="KnowledgeMcpPolicy" />, forwards what passes over the <see cref="KnowledgeMcpChannel" /> and writes
///     each answer as one line. A refused or failed request is answered with a JSON-RPC error and nothing is forwarded;
///     a refused notification is dropped. Standard output carries only protocol messages; this class logs fixed texts
///     only, never a value it received.
/// </summary>
public sealed class KnowledgeMcpServer
{
    /// <summary>JSON-RPC error code of a refusal or a failed forward.</summary>
    public const int RefusedCode = -32000;

    private static readonly JsonSerializerOptions Compact = new() { WriteIndented = false };

    private readonly KnowledgeMcpChannel _channel;
    private readonly ILogger _logger;
    private readonly KnowledgeMcpChannel _lookupChannel;
    private readonly SemaphoreSlim _lookupGate = new(1, 1);
    private readonly KnowledgeMcpPolicy _policy;
    private readonly Lock _writeLock = new();
    private readonly TextWriter _output;
    private bool _lookupReady;
    private int _lookupId;

    /// <summary>
    ///     Creates the server. <paramref name="channel" /> carries the session's messages; <paramref name="lookupChannel" />
    ///     is a second MCP session of its own with the same token but the claims of
    ///     <see cref="KnowledgeMcpClaims.ForPageCheck" /> (no session id, agent type octo-cli-check), used only to read a
    ///     page before an upsert, so the check is never recorded as a read of the session.
    /// </summary>
    public KnowledgeMcpServer(KnowledgeMcpChannel channel, KnowledgeMcpChannel lookupChannel, string tenantId,
        TextWriter output, ILogger logger)
    {
        _channel = channel;
        _lookupChannel = lookupChannel;
        _output = output;
        _logger = logger;
        _policy = new KnowledgeMcpPolicy(tenantId, LookupAsync);
    }

    /// <summary>Serves until <paramref name="input" /> ends; messages are handled concurrently, answers one per line.</summary>
    public async Task RunAsync(TextReader input, CancellationToken cancellationToken = default)
    {
        var running = new List<Task>();
        while (await input.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            running.Add(Task.Run(() => HandleAsync(line, cancellationToken), cancellationToken));
            running.RemoveAll(t => t.IsCompleted);
        }

        // the session closed its side: let the requests in flight answer, at most 30 seconds
        await Task.WhenAny(Task.WhenAll(running), Task.Delay(TimeSpan.FromSeconds(30), cancellationToken));
    }

    /// <summary>Handles one line of the session.</summary>
    public async Task HandleAsync(string line, CancellationToken cancellationToken = default)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(line);
            _ = (node as JsonObject)?.Count;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            node = null;
        }

        if (node is JsonArray)
        {
            // no batches: every message is checked on its own
            Write(Error(null, -32600, "batch not available"));
            return;
        }

        if (node is not JsonObject message)
        {
            Write(Error(null, -32700, "parse error"));
            return;
        }

        // every message with an id that is not an answer gets an answer, also one refused for a misspelt method
        var isRequest = message.ContainsKey("id") && !message.ContainsKey("result") && !message.ContainsKey("error");
        var id = message["id"]?.DeepClone();

        string? refusal;
        JsonObject? forward = null;
        try
        {
            refusal = await _policy.RefusalAsync(message, cancellationToken);
            if (refusal == null)
            {
                // only the checked members go out, never the session's own object (AB#11181, Tyr's review of #144)
                forward = KnowledgeMcpPolicy.Rebuild(message);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            refusal = "the request could not be checked; nothing was sent";
        }

        if (refusal != null || forward == null)
        {
            refusal ??= "the request could not be checked; nothing was sent";
            _logger.LogWarning("Knowledge MCP: a request was refused by the knowledge policy");
            if (isRequest)
            {
                Write(Error(id, RefusedCode, $"OctoMesh MCP proxy: {refusal}"));
            }

            return;
        }

        IReadOnlyList<JsonNode> answers;
        try
        {
            answers = await _channel.SendAsync(forward, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var reason = e is KnowledgeMcpException ? e.Message : $"request failed ({e.GetType().Name})";
            _logger.LogWarning("Knowledge MCP: a request was not forwarded: {Reason}", reason);
            if (isRequest)
            {
                Write(Error(id, RefusedCode, $"OctoMesh MCP proxy: {reason}"));
            }

            return;
        }

        foreach (var answer in answers)
        {
            Write(KnowledgeMcpPolicy.FilterAnswer(forward, answer));
        }
    }

    /// <summary>The knowledge_get answer of a page, over the server's own MCP session (opened on first use).</summary>
    private async Task<JsonNode?> LookupAsync(string slug, CancellationToken cancellationToken)
    {
        await _lookupGate.WaitAsync(cancellationToken);
        try
        {
            if (!_lookupReady)
            {
                var initialize = new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = NextLookupId(), ["method"] = "initialize",
                    ["params"] = new JsonObject
                    {
                        ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(),
                        ["clientInfo"] = new JsonObject { ["name"] = "octo-cli knowledge check", ["version"] = "1" }
                    }
                };
                var answers = await _lookupChannel.SendAsync(initialize, cancellationToken);
                if (!answers.Any(a => a is JsonObject o && o["result"] is JsonObject))
                {
                    return null;
                }

                await _lookupChannel.SendAsync(
                    new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, cancellationToken);
                _lookupReady = true;
            }

            var callId = NextLookupId();
            var call = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = callId, ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "knowledge_get",
                    ["arguments"] = new JsonObject { ["slug"] = slug, ["maxLength"] = 1000 }
                }
            };
            var result = await _lookupChannel.SendAsync(call, cancellationToken);
            return result.FirstOrDefault(a => a is JsonObject o && o["id"] is JsonValue v && v.TryGetValue<string>(out var s) &&
                                              s == callId);
        }
        catch (KnowledgeMcpException)
        {
            _lookupReady = false;
            return null;
        }
        finally
        {
            _lookupGate.Release();
        }
    }

    private string NextLookupId() => $"octo-cli-check-{Interlocked.Increment(ref _lookupId)}";

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private void Write(JsonNode message)
    {
        var text = message.ToJsonString(Compact);
        lock (_writeLock)
        {
            _output.Write(text);
            _output.Write('\n');
            _output.Flush();
        }
    }
}
