using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentSessions;

/// <summary>
///     The value rules of the session registry (<c>{AiServiceUrl}/{tenant}/v1/agentSessions</c> of the AI service): one
///     closed pattern per field, the publisher allow list of a report body and the guard of the two free texts (the status
///     sentence and the session name). The registry checks every value again.
///     <para>
///         Invariant: only ids and states leave the machine - no prompt, command text, path, tool output, transcript, host
///         name or IP address. The only free texts are one status sentence of at most <see cref="MaxStatus" /> characters
///         and the session name, each after <see cref="StatusProblem" />. A value that breaks its pattern stops the call
///         before anything is sent; every message names the rule, never the value.
///     </para>
/// </summary>
public static partial class AgentSessionRules
{
    /// <summary>The longest status sentence (characters, i.e. Unicode code points).</summary>
    public const int MaxStatus = 140;

    /// <summary>The longest session name (characters).</summary>
    public const int MaxSessionName = 80;

    /// <summary>What replaces a session name that breaks a rule; the name itself is never sent.</summary>
    public const string RefusedSessionName = "Session name withheld";

    /// <summary>The highest number of open permission prompts a report may carry.</summary>
    public const int MaxPendingPrompts = 50;

    /// <summary>The longest owner message (characters).</summary>
    public const int MaxMessage = 2000;

    /// <summary>The most lines of an owner message.</summary>
    public const int MaxMessageLines = 40;

    /// <summary>The most messages of one inbox read.</summary>
    public const int MaxInbox = 20;

    /// <summary>The states of a session.</summary>
    public static readonly IReadOnlyList<string> States = ["Working", "Waiting", "Stopped"];

    /// <summary>The closed step set of the registry (enum AgentSessionStep).</summary>
    public static readonly IReadOnlyList<string> Steps =
        ["Idle", "Building", "Testing", "InReview", "WaitingForCi", "PrOpen", "WaitingForDecision"];

    /// <summary>The next actions of a hand-over.</summary>
    public static readonly IReadOnlyList<string> NextActions =
        ["ContinueImplementation", "VerifyOnLane", "OpenPr", "WaitForReview", "WaitForDecision", "WaitForMerge", "Done"];

    /// <summary>The work item states a hand-over may name.</summary>
    public static readonly IReadOnlyList<string> WorkItemStates =
        ["New", "Design", "Planned", "Active", "Paused", "Resolved", "Closed", "Removed"];

    /// <summary>The answers to a permission prompt.</summary>
    public static readonly IReadOnlyList<string> PermissionAnswers = ["Allow", "Deny"];

    /// <summary>The delivery states of an owner message.</summary>
    public static readonly IReadOnlyList<string> MessageStates = ["Delivered", "Read", "Refused"];

    /// <summary>
    ///     The publisher allow list: the only keys a report body may hold (the session id travels in the path).
    /// </summary>
    public static readonly IReadOnlySet<string> BodyKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "agentType", "state", "currentStep", "statusSentence", "pullRequestUrl", "attachRef", "featureRef", "laneId",
        "workstationId", "pluginVersion", "pendingPermissionPromptCount", "permissionAnswer", "permissionToolUseId",
        "sessionName"
    };

    /// <summary>The one key whose value is a number (0..<see cref="MaxPendingPrompts" />), not a string.</summary>
    public const string CountKey = "pendingPermissionPromptCount";

    private const RegexOptions Plain = RegexOptions.CultureInvariant;
    private const RegexOptions NoCase = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    /// <summary>A session id: a UUID.</summary>
    [GeneratedRegex(@"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z", Plain)]
    public static partial Regex Session();

    /// <summary>An agent type: <c>main</c> or a role id.</summary>
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._:-]{0,79}\z", Plain)]
    public static partial Regex AgentType();

    /// <summary>A work item reference, e.g. <c>AB#10088</c>.</summary>
    [GeneratedRegex(@"\AAB#[0-9]{1,7}\z", Plain)]
    public static partial Regex WorkItem();

    /// <summary>A lane id.</summary>
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,62}\z", Plain)]
    public static partial Regex Lane();

    /// <summary>A workstation id.</summary>
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,31}\z", Plain)]
    public static partial Regex Workstation();

    /// <summary>A version major.minor.patch.</summary>
    [GeneratedRegex(@"\A[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}\z", Plain)]
    public static partial Regex PluginVersion();

    /// <summary>A repository name.</summary>
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z", Plain)]
    public static partial Regex Repo();

    /// <summary>A branch name.</summary>
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._/#-]{0,199}\z", Plain)]
    public static partial Regex Branch();

    /// <summary>A full commit id.</summary>
    [GeneratedRegex(@"\A[0-9a-f]{40}\z", Plain)]
    public static partial Regex Sha();

    /// <summary>A time stamp as the registry writes it (ISO 8601, optional fraction, Z or an offset).</summary>
    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?(Z|[+-][0-9]{2}:[0-9]{2})\z", Plain)]
    public static partial Regex Timestamp();

    /// <summary>A pull request of the organisation meshmakers, nothing after its number.</summary>
    [GeneratedRegex(
        @"\A(https://github\.com/meshmakers/[A-Za-z0-9][A-Za-z0-9._-]{0,99}/pull/[1-9][0-9]{0,6}|https://dev\.azure\.com/meshmakers/[A-Za-z0-9][A-Za-z0-9._-]{0,63}/_git/[A-Za-z0-9][A-Za-z0-9._-]{0,99}/pullrequest/[1-9][0-9]{0,6})\z",
        Plain)]
    public static partial Regex PrUrl();

    /// <summary>The id of a background session: 8 hex characters or a UUID.</summary>
    [GeneratedRegex(
        @"\A([0-9a-fA-F]{8}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\z", Plain)]
    public static partial Regex AttachRef();

    /// <summary>The engine's id of a tool call.</summary>
    [GeneratedRegex(@"\Atoolu_[A-Za-z0-9_-]{8,64}\z", Plain)]
    public static partial Regex ToolUseId();

    /// <summary>The id of an owner message (an object id).</summary>
    [GeneratedRegex(@"\A[0-9a-f]{24}\z", Plain)]
    public static partial Regex MessageId();

    [GeneratedRegex(@"\A[0-9]{1,2}\z", Plain)]
    private static partial Regex Count();

    // The shared rejections of every id value: a path or URL, an IPv4 address, a host name, a run of 24 or more letters
    // and digits.
    [GeneratedRegex(@"(^[/~]|//|\\)", Plain)]
    private static partial Regex PathMark();

    [GeneratedRegex(@"\d{1,3}(\.\d{1,3}){3}", Plain)]
    private static partial Regex Ipv4();

    [GeneratedRegex(
        @"(^|[^A-Za-z0-9.-])[a-z0-9-]+(\.[a-z0-9-]+)*\.(com|net|org|io|cloud|dev|app|local|internal|lan|svc|cluster|at|de|eu|ch|uk|us)(?![A-Za-z0-9-])",
        NoCase)]
    private static partial Regex HostName();

    [GeneratedRegex("[A-Za-z0-9]{24,}", Plain)]
    private static partial Regex TokenRun();

    // The status sentence guard: the registry's SessionStatusRules, the content guard's secret shapes and the shape of
    // command output.
    [GeneratedRegex(@"[<>`]|\]\(|&(#[0-9]+|#x[0-9a-fA-F]+|[A-Za-z]+);", Plain)]
    private static partial Regex StatusMarkup();

    [GeneratedRegex(
        @"(^|[\s""'(=:,;])(/|~[A-Za-z0-9._-]*/)|\b[A-Za-z]:[\\/]|\\|\.\./|[A-Za-z][A-Za-z0-9+.-]*://|//|\bwww\.|(^|\s)~",
        NoCase)]
    private static partial Regex StatusPathOrUrl();

    [GeneratedRegex(
        @"\b(gh[pousr]_[A-Za-z0-9]{8,}|github_pat_[A-Za-z0-9_]{8,})|\beyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}|\b(AKIA|ASIA)[A-Z0-9]{8,}|\bxox[abprs]-[A-Za-z0-9-]{6,}|\bnpm_[A-Za-z0-9]{8,}|-----BEGIN|PRIVATE KEY|\b(sig|code|sv|se|sp|sr|skoid|sktid)=[A-Za-z0-9%/+=_-]{8,}",
        Plain)]
    private static partial Regex StatusSecret();

    [GeneratedRegex(
        @"\b(pass(word|wd|wort)?|kennwort|pwd|secret|client[_-]?secret|token|access[_-]?token|api[_-]?key|private[_-]?key|credentials?|accountkey|sharedaccesskey)[""']?\s*[:=]|\bbearer\s+\S{6,}|\bbasic\s+[A-Za-z0-9+/=]{8,}",
        NoCase)]
    private static partial Regex StatusCredential();

    [GeneratedRegex(
        @"^\s*(\$|#|>|%|>>>|PS [A-Za-z]:)\s|Traceback \(most recent call|\s{3,}|\b(CS|MSB|NU|NETSDK|TS)\d{4}\b|\b(exit (code|status)|returned non-zero)\b",
        NoCase)]
    private static partial Regex CommandOutput();

    [GeneratedRegex(@"<[/!?A-Za-z]", Plain)]
    private static partial Regex MessageMarkup();

    [GeneratedRegex(@"\s+", Plain)]
    private static partial Regex WhiteSpaceRun();

    // The last letter a sentence may hold (Latin-1 Supplement and Latin Extended-A); a letter beyond it can look like a
    // Latin one (Cyrillic "а") and hide a word from the patterns.
    private const int LastLatin = 0x17F;

    /// <summary>
    ///     The secret shapes of the content guard (the same list the octo-claude-pm content guard reads). When the list is
    ///     empty every sentence is dropped (fail closed); tests replace it to show that.
    /// </summary>
    internal static IReadOnlyList<Regex> SecretShapes { get; set; } = DefaultSecretShapes();

    private static IReadOnlyList<Regex> DefaultSecretShapes()
    {
        string[] patterns =
        [
            "-----BEGIN [A-Z ]*PRIVATE KEY-----",
            @"\b(AKIA|ASIA)[0-9A-Z]{16}\b",
            @"\b(gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{40,})\b",
            @"\bxox[abposr]-[A-Za-z0-9-]{10,}\b",
            @"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}",
            @"\bBearer\s+[A-Za-z0-9._~+/-]{20,}=*",
            @"(?i)\b(password|pwd)\s*=\s*[^;\s<>{}*]{6,}",
            @"(?i)\b(password|passwd|secret|client[_-]?secret|api[_-]?key|access[_-]?token|token)\b[""']?\s*[:=]\s*[""']?(?![<{$*]|x{3}|\.\.\.)[A-Za-z0-9_\-+/=.!@#%^&]{12,}",
            @"\b[a-z][a-z0-9+.-]*://[^\s/:@]+:[^\s/@]{4,}@",
            @"\bsk-ant-[A-Za-z0-9_-]{20,}",
            @"\bsk-(?:proj|svcacct|admin)-[A-Za-z0-9_-]{20,}|\bsk-[A-Za-z0-9]{40,}",
            @"\bgl(?:pat|dt|ptt|rt)-[A-Za-z0-9_-]{20,}",
            @"\bAIza[0-9A-Za-z_-]{35}",
            @"\b(?:(?:sk|rk)_(?:live|test)_|whsec_)[A-Za-z0-9]{16,}",
            @"\bxapp-[A-Za-z0-9-]{20,}",
            @"\bGOCSPX-[A-Za-z0-9_-]{20,}",
            @"\bhf_[A-Za-z0-9]{30,}",
            @"\bnpm_[A-Za-z0-9]{30,}",
            @"\bSK[0-9a-fA-F]{32}\b",
            @"\bSG\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}",
            @"(?i)\b(?:AccountKey|SharedAccessKey)\s*=\s*[A-Za-z0-9+/=]{8,}"
        ];
        try
        {
            return patterns.Select(p => new Regex(p, Plain, TimeSpan.FromSeconds(1))).ToArray();
        }
        catch (ArgumentException)
        {
            // the sentence guard never depends on the list loading: an empty list drops every sentence
            return [];
        }
    }

    /// <summary>True when the value holds a path, URL, IPv4 address, host name or a token-like run.</summary>
    public static bool Sensitive(string value) =>
        PathMark().IsMatch(value) || Ipv4().IsMatch(value) || HostName().IsMatch(value) || TokenRun().IsMatch(value);

    /// <summary>
    ///     The value when it matches <paramref name="pattern" /> and holds nothing sensitive; null when it is optional and
    ///     empty.
    /// </summary>
    /// <exception cref="CommandExitException">Exit -1; the message names the field, never the value.</exception>
    public static string? Checked(string? value, Regex pattern, string field, bool required = false)
    {
        if (string.IsNullOrEmpty(value))
        {
            return required ? throw Refused($"{field} is required") : null;
        }

        if (!pattern.IsMatch(value) || Sensitive(value))
        {
            throw Refused($"{field} is not a valid value (ids and states only: no path, host, IP, token or text)");
        }

        return value;
    }

    /// <summary>The session id in lower case, or a refusal.</summary>
    public static string SessionId(string? value) =>
        value != null && Session().IsMatch(value)
            ? value.ToLowerInvariant()
            : throw Refused("--session must be the session's UUID (default: CLAUDE_CODE_SESSION_ID of the running session)");

    /// <summary>
    ///     The sentence cut to one line: the final line break a shell adds and the surrounding blanks are removed. Any
    ///     other line break stays and makes <see cref="StatusProblem" /> drop the sentence.
    /// </summary>
    public static string StatusSentence(string raw) => raw.TrimEnd('\r', '\n').Trim(' ');

    /// <summary>The rule a status sentence breaks, or null when it may be published. Never returns the value.</summary>
    public static string? StatusProblem(string sentence)
    {
        if (!TryRunes(sentence, out var runes) ||
            runes.Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
        {
            return "one line of plain text only (no line break, control or invisible character)";
        }

        if (!string.Equals(sentence.Normalize(NormalizationForm.FormKC), sentence, StringComparison.Ordinal))
        {
            return "plain characters only (the sentence must not change under NFKC normalisation)";
        }

        if (runes.Any(r => Rune.IsLetter(r) && r.Value > LastLatin))
        {
            return "Latin letters only";
        }

        if (runes.Count > MaxStatus)
        {
            return $"at most {MaxStatus} characters";
        }

        if (CommandOutput().IsMatch(sentence))
        {
            return "no command output";
        }

        if (StatusMarkup().IsMatch(sentence))
        {
            return "no markup";
        }

        if (StatusPathOrUrl().IsMatch(sentence) || Sensitive(sentence))
        {
            return "no absolute or home path, URL, host name, IP address or token-like value (repository-relative paths are fine)";
        }

        var shapes = SecretShapes;
        if (shapes.Count == 0)
        {
            return "the content guard's secret patterns could not be loaded (fail closed)";
        }

        if (StatusSecret().IsMatch(sentence) || StatusCredential().IsMatch(sentence) || shapes.Any(p => p.IsMatch(sentence)))
        {
            return "no credential or secret";
        }

        return null;
    }

    /// <summary>
    ///     The session name as it may leave the machine: white space runs become one blank, control, format, private-use,
    ///     unassigned and lone surrogate characters go, the rest is cut to <see cref="MaxSessionName" /> characters. A name
    ///     that then breaks a rule of <see cref="StatusProblem" /> is replaced by <see cref="RefusedSessionName" />;
    ///     <paramref name="note" /> names the rule, never the value.
    /// </summary>
    public static string SessionNameValue(string raw, Action<string> note)
    {
        var text = WhiteSpaceRun().Replace(raw, " ");
        var kept = new StringBuilder();
        foreach (var rune in Runes(text))
        {
            if (rune is not { } r || Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }

            kept.Append(r.ToString());
        }

        var cut = string.Concat(Runes(kept.ToString().Trim()).Take(MaxSessionName).Select(r => r!.Value.ToString()))
            .TrimEnd();
        if (cut.Length == 0)
        {
            return string.Empty;
        }

        var problem = StatusProblem(cut);
        if (problem == null)
        {
            return cut;
        }

        note($"session name withheld - {problem}");
        return RefusedSessionName;
    }

    /// <summary>
    ///     The rule an owner message breaks, or null when it may be shown to the session: plain text of 1 to
    ///     <see cref="MaxMessage" /> characters and fewer than <see cref="MaxMessageLines" /> line breaks, no control
    ///     character but line break and tab, no invisible or direction-changing character, no markup. Never returns the
    ///     value.
    /// </summary>
    public static string? MessageProblem(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
        {
            return "empty";
        }

        if (!TryRunes(text, out var runes))
        {
            return "plain text only (no control or invisible character)";
        }

        if (runes.Count > MaxMessage)
        {
            return $"at most {MaxMessage} characters";
        }

        if (text.Count(c => c == '\n') >= MaxMessageLines)
        {
            return $"at most {MaxMessageLines} lines";
        }

        if (runes.Any(r => (Rune.GetUnicodeCategory(r) == UnicodeCategory.Control && r.Value is not ('\n' or '\t')) ||
                           Rune.GetUnicodeCategory(r) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                               or UnicodeCategory.ParagraphSeparator))
        {
            return "plain text only (no control or invisible character)";
        }

        return MessageMarkup().IsMatch(text) ? "no markup" : null;
    }

    /// <summary>
    ///     The checked inbox: each message with a valid id, a string sentAt of at most 40 characters and a text that passes
    ///     <see cref="MessageProblem" /> under "messages" (only these three keys), the ids of the others under "refused";
    ///     at most <see cref="MaxInbox" /> rows in all, oldest first as the service sends them. An answer of another shape
    ///     is an empty inbox.
    /// </summary>
    public static JsonObject InboxResult(JsonNode? answer)
    {
        var messages = new JsonArray();
        var refused = new JsonArray();
        var rows = answer is JsonObject o && o.TryGetPropertyValue("messages", out var m) && m is JsonArray a
            ? a
            : [];
        foreach (var row in rows.Take(MaxInbox))
        {
            if (row is not JsonObject message || Text(message, "messageId") is not { } id || !MessageId().IsMatch(id))
            {
                continue;
            }

            var sent = Text(message, "sentAt");
            var text = message.TryGetPropertyValue("text", out var t) ? t : null;
            if (MessageProblem(text) == null && sent != null && sent.EnumerateRunes().Count() <= 40)
            {
                messages.Add(new JsonObject
                {
                    ["messageId"] = id, ["text"] = text!.GetValue<string>(), ["sentAt"] = sent
                });
            }
            else
            {
                refused.Add(id);
            }
        }

        return new JsonObject { ["messages"] = messages, ["refused"] = refused };
    }

    /// <summary>
    ///     The publisher allow list: every key in <see cref="BodyKeys" />, every value a string, the count key an integer
    ///     from 0 to <see cref="MaxPendingPrompts" />.
    /// </summary>
    /// <exception cref="CommandExitException">Exit -1: a key outside the list or a value of another type.</exception>
    public static JsonObject CheckedBody(JsonObject body)
    {
        foreach (var (key, value) in body)
        {
            var allowed = BodyKeys.Contains(key) && value is JsonValue v &&
                          (key == CountKey
                              ? v.GetValueKind() == System.Text.Json.JsonValueKind.Number && v.TryGetValue<int>(out var n) &&
                                n is >= 0 and <= MaxPendingPrompts
                              : v.GetValueKind() == System.Text.Json.JsonValueKind.String);
            if (!allowed)
            {
                throw Refused("the report body holds a key outside the publisher allow list");
            }
        }

        return body;
    }

    /// <summary>The count of open permission prompts, or a refusal (0..<see cref="MaxPendingPrompts" />, ASCII digits).</summary>
    public static int PendingPrompts(string value) =>
        Count().IsMatch(value) && int.Parse(value, CultureInfo.InvariantCulture) is var n and <= MaxPendingPrompts
            ? n
            : throw Refused($"--pending-permissions must be a whole number from 0 to {MaxPendingPrompts}");

    /// <summary>A refused argument (exit -1); the message names the rule, never the value.</summary>
    public static CommandExitException Refused(string message) => new(-1, message);

    private static string? Text(JsonObject o, string name) =>
        o.TryGetPropertyValue(name, out var node) && node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? v.GetValue<string>()
            : null;

    /// <summary>The code points of the text; false when it holds a lone surrogate (no text the registry could check).</summary>
    private static bool TryRunes(string text, out List<Rune> runes)
    {
        runes = [];
        foreach (var rune in Runes(text))
        {
            if (rune is not { } r)
            {
                return false;
            }

            runes.Add(r);
        }

        return true;
    }

    /// <summary>The code points of the text; null for a lone surrogate.</summary>
    private static IEnumerable<Rune?> Runes(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                yield return new Rune(text[i], text[i + 1]);
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                yield return null;
            }
            else
            {
                yield return new Rune(text[i]);
            }
        }
    }
}
