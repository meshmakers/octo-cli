using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.Sdk.ServiceClient;

namespace Meshmakers.Octo.Frontend.ManagementTool.Commands.Implementations.Communication;

/// <summary>
///     AB#9387: reads the selection options of <c>DeployTriggers</c> and <c>UndeployTriggers</c>: <c>-tids</c> (comma-separated
///     trigger RtIds), <c>-pid</c> (the triggers of one pipeline) or <c>-dfid</c> (the triggers of one data flow), at most one
///     of them. Without any of them the command acts on every trigger of the tenant, as before. The server validates the
///     selection (System.Communication 4.22.0 <c>PipelineTrigger.DeployAll-1</c> / <c>UndeployAll-1</c>, parameters
///     <c>triggerRtIds</c>, <c>pipelineRtId</c>, <c>dataFlowRtId</c>: unknown, foreign or non-trigger ids, more than one kind).
/// </summary>
/// <remarks>
///     <para>
///         Every given id must be a runtime id (<see cref="CommunicationMethodCall.RequireObjectId" />), and <c>-tids</c> must
///         name at least one (<c>-tids ","</c> or a blank value is refused). Both end the command before any call with a
///         <see cref="ServiceClientException" />: the method documents declare the ids as <c>OctoObjectId</c>, so the asset
///         repository would refuse such a variable in GraphQL validation, and the command would then wrongly name an older
///         server (System.Communication 4.22.0) as the cause. With valid ids that message only appears when the server really
///         lacks the selection parameters.
///     </para>
///     <para>
///         The commands declare the three options in their own constructors with literal texts: the command-reference
///         generator (octo-cli <c>CommandReferenceGenerator</c>) reads the <c>AddArgument</c> calls of the command's
///         constructor only.
///     </para>
/// </remarks>
internal static class PipelineTriggerSelectionArguments
{
    /// <summary>
    ///     The selection; <see cref="Selection.IsAll" /> when none of the options is used. Throws a
    ///     <see cref="ServiceClientException" /> for an id that is no runtime id or an empty <c>-tids</c> list.
    /// </summary>
    public static Selection Read(ICommandArgumentValue arguments, IArgument triggerRtIds, IArgument pipelineRtId,
        IArgument dataFlowRtId)
    {
        IReadOnlyList<string>? triggers = null;
        if (arguments.IsArgumentUsed(triggerRtIds))
        {
            triggers = (arguments.GetArgumentScalarValue<string>(triggerRtIds) ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(id => CommunicationMethodCall.RequireObjectId(id, "TriggerRtId"))
                .ToList();
            if (triggers.Count == 0)
            {
                throw new ServiceClientException(
                    "TriggerRtIds is empty: give at least one trigger runtime id with -tids (comma-separated), " +
                    "or leave -tids out to act on every trigger of the tenant.");
            }
        }

        var pipeline = arguments.IsArgumentUsed(pipelineRtId)
            ? CommunicationMethodCall.RequireObjectId(arguments.GetArgumentScalarValue<string>(pipelineRtId) ?? string.Empty,
                "PipelineRtId")
            : null;
        var dataFlow = arguments.IsArgumentUsed(dataFlowRtId)
            ? CommunicationMethodCall.RequireObjectId(arguments.GetArgumentScalarValue<string>(dataFlowRtId) ?? string.Empty,
                "DataFlowRtId")
            : null;

        return new Selection(triggers, pipeline, dataFlow);
    }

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
