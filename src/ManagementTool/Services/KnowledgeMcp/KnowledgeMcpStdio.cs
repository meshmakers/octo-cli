using System.Text;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.KnowledgeMcp;

/// <summary>The protocol streams of <c>ServeKnowledgeMcp</c>: messages in on standard input, answers out on standard output.</summary>
public interface IKnowledgeMcpStdio
{
    /// <summary>
    ///     Opens both streams. From then on only the returned writer reaches standard output: every other console write
    ///     (a log line, a stray message) goes to standard error, so standard output carries protocol messages only.
    /// </summary>
    (TextReader Input, TextWriter Output) Open();
}

/// <inheritdoc />
public sealed class KnowledgeMcpStdio : IKnowledgeMcpStdio
{
    /// <inheritdoc />
    public (TextReader Input, TextWriter Output) Open()
    {
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = false };
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        Console.SetOut(Console.Error);
        return (input, output);
    }
}
