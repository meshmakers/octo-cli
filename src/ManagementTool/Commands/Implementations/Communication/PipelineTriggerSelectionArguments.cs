using Meshmakers.Common.CommandLineParser;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication;

/// <summary>
///     AB#9387: reads the selection options of <c>DeployTriggers</c> and <c>UndeployTriggers</c>: <c>-tids</c> (comma-separated
///     trigger RtIds), <c>-pid</c> (the triggers of one pipeline) or <c>-dfid</c> (the triggers of one data flow), at most one
///     of them. Without any of them the command acts on every trigger of the tenant, as before. The server validates the ids
///     (System.Communication 4.22.0 <c>PipelineTrigger.DeployAll-1</c> / <c>UndeployAll-1</c>, parameters
///     <c>triggerRtIds</c>, <c>pipelineRtId</c>, <c>dataFlowRtId</c>); this class only reads and passes them.
/// </summary>
/// <remarks>
///     The commands declare the three options in their own constructors with literal texts: the command-reference generator
///     (octo-cli <c>CommandReferenceGenerator</c>) reads the <c>AddArgument</c> calls of the command's constructor only.
/// </remarks>
internal static class PipelineTriggerSelectionArguments
{
    /// <summary>The selection; <see cref="Selection.IsAll" /> when none of the options is used.</summary>
    public static Selection Read(ICommandArgumentValue arguments, IArgument triggerRtIds, IArgument pipelineRtId,
        IArgument dataFlowRtId) =>
        new(
            arguments.IsArgumentUsed(triggerRtIds)
                ? arguments.GetArgumentScalarValue<string>(triggerRtIds)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null,
            arguments.IsArgumentUsed(pipelineRtId) ? arguments.GetArgumentScalarValue<string>(pipelineRtId) : null,
            arguments.IsArgumentUsed(dataFlowRtId) ? arguments.GetArgumentScalarValue<string>(dataFlowRtId) : null);

    /// <summary>The selection as given on the command line.</summary>
    internal sealed record Selection(IReadOnlyList<string>? TriggerRtIds, string? PipelineRtId, string? DataFlowRtId)
    {
        public bool IsAll => TriggerRtIds is null && PipelineRtId is null && DataFlowRtId is null;

        /// <summary>A text for the log line, e.g. "the triggers of pipeline 65f…" or "all triggers".</summary>
        public override string ToString() =>
            TriggerRtIds is not null ? $"triggers {string.Join(", ", TriggerRtIds)}"
            : PipelineRtId is not null ? $"the triggers of pipeline {PipelineRtId}"
            : DataFlowRtId is not null ? $"the triggers of data flow {DataFlowRtId}"
            : "all triggers";
    }
}
