using System.Text.Json.Nodes;
using static Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions.AgentSessionRules;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions;

/// <summary>The raw values of one report, as given on the command line or taken from a hook payload.</summary>
public sealed record AgentSessionReportInput
{
    /// <summary>Working, Waiting or Stopped.</summary>
    public string? State { get; init; }

    /// <summary>The agent type (default <c>main</c>).</summary>
    public string? AgentType { get; init; }

    /// <summary>The Feature, AB#&lt;id&gt;.</summary>
    public string? Feature { get; init; }

    /// <summary>The lane id.</summary>
    public string? Lane { get; init; }

    /// <summary>The workstation id.</summary>
    public string? Workstation { get; init; }

    /// <summary>The version of the tool set that reports.</summary>
    public string? PluginVersion { get; init; }

    /// <summary>The current step (closed set).</summary>
    public string? Step { get; init; }

    /// <summary>The session's pull request URL.</summary>
    public string? PullRequest { get; init; }

    /// <summary>The background session's short id.</summary>
    public string? AttachRef { get; init; }

    /// <summary>The open permission prompts (0..50).</summary>
    public string? PendingPermissions { get; init; }

    /// <summary>The answer to one permission prompt: Allow or Deny.</summary>
    public string? PermissionAnswer { get; init; }

    /// <summary>The tool use id the answered prompt was for.</summary>
    public string? PermissionToolUseId { get; init; }

    /// <summary>The status sentence (guarded).</summary>
    public string? Status { get; init; }

    /// <summary>The session name (guarded).</summary>
    public string? SessionName { get; init; }
}

/// <summary>The raw values of one hand-over.</summary>
public sealed record AgentSessionHandoverInput
{
    /// <summary>The Feature, AB#&lt;id&gt;.</summary>
    public string? Feature { get; init; }

    /// <summary>The next action (closed set).</summary>
    public string? Next { get; init; }

    /// <summary>The lane id.</summary>
    public string? Lane { get; init; }

    /// <summary>Branches as <c>&lt;repo&gt;=&lt;branch&gt;[@&lt;sha&gt;]</c>.</summary>
    public IReadOnlyList<string> Branches { get; init; } = [];

    /// <summary>Work items as <c>AB#&lt;id&gt;=&lt;State&gt;</c>.</summary>
    public IReadOnlyList<string> WorkItems { get; init; } = [];

    /// <summary>True when the session id was given explicitly (<c>--session</c>).</summary>
    public bool SessionGiven { get; init; }
}

/// <summary>
///     Builds the checked bodies of the session registry: a value outside its pattern stops the call before anything is
///     sent; a status sentence or session name that breaks a rule is left out (or replaced) with a note naming the rule.
/// </summary>
public static class AgentSessionBodies
{
    /// <summary>The checked body of a report (<c>PUT agentSessions/{sessionId}</c>).</summary>
    /// <exception cref="CommandExitException">Exit -1 for a value outside its pattern; nothing is sent.</exception>
    public static JsonObject Report(AgentSessionReportInput input, Action<string> note)
    {
        if (input.State == null || !States.Contains(input.State))
        {
            throw Refused("--state must be Working, Waiting or Stopped");
        }

        var body = new JsonObject
        {
            ["agentType"] = Checked(input.AgentType ?? "main", AgentType(), "--agent-type", required: true),
            ["state"] = input.State
        };
        foreach (var (key, value, pattern, flag) in new[]
                 {
                     ("featureRef", input.Feature, WorkItem(), "--feature"), ("laneId", input.Lane, Lane(), "--lane"),
                     ("workstationId", input.Workstation, Workstation(), "--workstation"),
                     ("pluginVersion", input.PluginVersion, PluginVersion(), "--plugin-version")
                 })
        {
            if (Checked(value, pattern, flag) is { } v)
            {
                body[key] = v;
            }
        }

        if (input.Step != null)
        {
            body["currentStep"] = Steps.Contains(input.Step)
                ? input.Step
                : throw Refused("--step must be one of " + string.Join(", ", Steps));
        }

        if (input.PullRequest != null)
        {
            body["pullRequestUrl"] = PrUrl().IsMatch(input.PullRequest)
                ? input.PullRequest
                : throw Refused("--pr must be https://github.com/meshmakers/<repo>/pull/<n> or " +
                                "https://dev.azure.com/meshmakers/<project>/_git/<repo>/pullrequest/<n>");
        }

        if (input.AttachRef != null)
        {
            body["attachRef"] = AttachRef().IsMatch(input.AttachRef)
                ? input.AttachRef.ToLowerInvariant()
                : throw Refused("--attach-ref must be the background session's id: 8 hexadecimal characters or a UUID");
        }

        if (input.PendingPermissions != null)
        {
            body[CountKey] = PendingPrompts(input.PendingPermissions);
        }

        if (input.PermissionToolUseId != null && input.PermissionAnswer == null)
        {
            throw Refused("--permission-tool-use-id needs --permission-answer");
        }

        if (input.PermissionAnswer != null)
        {
            body["permissionAnswer"] = PermissionAnswers.Contains(input.PermissionAnswer)
                ? input.PermissionAnswer
                : throw Refused("--permission-answer must be Allow or Deny");
            if (input.PermissionToolUseId != null)
            {
                body["permissionToolUseId"] = ToolUseId().IsMatch(input.PermissionToolUseId)
                    ? input.PermissionToolUseId
                    : throw Refused("--permission-tool-use-id must be the engine's tool use id (toolu_ and 8 to 64 " +
                                    "letters, digits, _ or -)");
            }
        }

        if (input.Status != null)
        {
            var sentence = StatusSentence(input.Status);
            var problem = sentence.Length > 0 ? StatusProblem(sentence) : "empty";
            if (problem != null)
            {
                note($"status sentence left out: {problem}");
            }
            else
            {
                body["statusSentence"] = sentence;
            }
        }

        if (input.SessionName != null)
        {
            body["sessionName"] = SessionNameValue(input.SessionName, note);
        }

        return CheckedBody(body);
    }

    /// <summary>The checked body of a hand-over (<c>POST agentSessions/{sessionId}/handovers</c>).</summary>
    /// <exception cref="CommandExitException">Exit -1 for a value outside its pattern; nothing is sent.</exception>
    public static JsonObject Handover(AgentSessionHandoverInput input)
    {
        if (input.Next == null || !NextActions.Contains(input.Next))
        {
            throw Refused("--next must be one of " + string.Join(", ", NextActions));
        }

        var branches = new JsonArray();
        foreach (var raw in input.Branches)
        {
            var eq = raw.IndexOf('=');
            if (eq < 0)
            {
                throw Refused("--branch must be <repo>=<branch>[@<sha>]");
            }

            var repo = raw[..eq];
            var rest = raw[(eq + 1)..];
            var at = rest.IndexOf('@');
            var name = at < 0 ? rest : rest[..at];
            var sha = at < 0 ? string.Empty : rest[(at + 1)..];
            var branch = Checked(name, Branch(), "--branch branch", required: true)!;
            if (branch.Contains("//", StringComparison.Ordinal) || branch.Contains("..", StringComparison.Ordinal) ||
                branch.EndsWith('/'))
            {
                throw Refused("--branch branch must be a branch name, not a path");
            }

            var entry = new JsonObject
            {
                ["repo"] = Checked(repo, Repo(), "--branch repo", required: true), ["branch"] = branch
            };
            if (sha.Length > 0)
            {
                entry["headSha"] = Sha().IsMatch(sha) ? sha : throw Refused("--branch sha must be a 40-character commit id");
            }

            branches.Add(entry);
        }

        var items = new JsonArray();
        foreach (var raw in input.WorkItems)
        {
            var eq = raw.IndexOf('=');
            var state = eq < 0 ? null : raw[(eq + 1)..];
            if (state == null || !WorkItemStates.Contains(state))
            {
                throw Refused("--work-item must be AB#<id>=<State>, State one of " + string.Join(", ", WorkItemStates));
            }

            items.Add(new JsonObject
            {
                ["workItemRef"] = Checked(raw[..eq], WorkItem(), "--work-item", required: true), ["state"] = state
            });
        }

        if (branches.Count > 20 || items.Count > 20)
        {
            throw Refused("at most 20 branches and 20 work items");
        }

        var body = new JsonObject
        {
            ["featureRef"] = Checked(input.Feature, WorkItem(), "--feature", required: true),
            ["nextAction"] = input.Next, ["branches"] = branches, ["workItemStates"] = items
        };
        if (Checked(input.Lane, Lane(), "--lane") is { } lane)
        {
            body["laneId"] = lane;
        }

        return body;
    }

    /// <summary>
    ///     A session the octo-claude-pm session commander started (its settings carry <c>OCTO_SESSION_COMMANDER=1</c> and
    ///     <c>OCTO_SESSION_FEATURE=AB#&lt;n&gt;</c>) writes only its own hand-over: its Feature, no <c>--session</c>, only
    ///     its own branch in a repository it started with or its lane holds, only its Feature and the work items it started
    ///     with, only its own lane (fail closed). A hand-over carries the scope forward or narrows it, never extends it.
    /// </summary>
    /// <exception cref="CommandExitException">Exit -1; nothing is sent.</exception>
    public static void CommanderHandoverCheck(AgentSessionHandoverInput input, Func<string, string?> environment)
    {
        if (environment("OCTO_SESSION_COMMANDER") != "1" || environment("OCTO_SESSION_FEATURE") is not { } own)
        {
            return;
        }

        if (!WorkItem().IsMatch(own) || input.Feature != own)
        {
            throw Refused("a commander session writes the hand-over of its own Feature only");
        }

        if (input.SessionGiven)
        {
            throw Refused("a commander session writes its own hand-over: --session is not accepted");
        }

        var branch = environment("OCTO_SESSION_BRANCH") ?? string.Empty;
        foreach (var raw in input.Branches)
        {
            var eq = raw.IndexOf('=');
            var repo = eq < 0 ? raw : raw[..eq];
            var rest = eq < 0 ? string.Empty : raw[(eq + 1)..];
            var at = rest.IndexOf('@');
            var named = at < 0 ? rest : rest[..at];
            if (branch.Length == 0 || named != branch)
            {
                throw Refused("a commander session names only its own branch in --branch");
            }

            if (!CommanderRepoAllowed(repo, environment))
            {
                throw Refused("a commander session names only the repositories of its lane in --branch");
            }
        }

        var allowed = new HashSet<string>(StringComparer.Ordinal) { own };
        allowed.UnionWith(EnvironmentList(environment, "OCTO_SESSION_WORK_ITEMS", WorkItem()));
        foreach (var raw in input.WorkItems)
        {
            var eq = raw.IndexOf('=');
            if (!allowed.Contains(eq < 0 ? raw : raw[..eq]))
            {
                throw Refused("a commander session names only its Feature and the work items it started with in " +
                              "--work-item; ask the lead for new scope");
            }
        }

        var lane = environment("OCTO_SESSION_LANE") ?? string.Empty;
        if (input.Lane != null && (lane.Length == 0 || input.Lane != lane))
        {
            throw Refused("a commander session names only its own lane in --lane");
        }
    }

    /// <summary>
    ///     True when <paramref name="repo" /> is a repository the commander started the session with
    ///     (<c>OCTO_SESSION_REPOS</c>) or a git checkout directly in one of its lane folders (<c>OCTO_SESSION_LANE_DIRS</c>):
    ///     a real folder, no link on the way, with its own <c>.git</c>. Fail closed: no variable, no repository.
    /// </summary>
    public static bool CommanderRepoAllowed(string repo, Func<string, string?> environment)
    {
        if (!Repo().IsMatch(repo) || repo is "." or "..")
        {
            return false;
        }

        if (EnvironmentList(environment, "OCTO_SESSION_REPOS", Repo()).Contains(repo))
        {
            return true;
        }

        foreach (var folder in (environment("OCTO_SESSION_LANE_DIRS") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (folder.Length == 0 || !Path.IsPathFullyQualified(folder) || !IsRealPath(folder))
            {
                continue;
            }

            var path = Path.Combine(folder, repo);
            if (IsRealPath(path) && Directory.Exists(path) &&
                (Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git"))))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> EnvironmentList(Func<string, string?> environment, string name,
        System.Text.RegularExpressions.Regex pattern) =>
        // names, not paths: ':'-separated as the session commander writes them
        (environment(name) ?? string.Empty).Split(':')
        .Where(v => v.Length > 0 && pattern.IsMatch(v));

    /// <summary>True when the path is in its full, normalised form and no part of it is a link.</summary>
    private static bool IsRealPath(string path)
    {
        if (!string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal) ||
            (path.Length > 1 && Path.EndsInDirectorySeparator(path)))
        {
            return false;
        }

        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            var info = new FileInfo(current);
            if (info.Exists || Directory.Exists(current))
            {
                if (info.LinkTarget != null || new DirectoryInfo(current).LinkTarget != null)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
