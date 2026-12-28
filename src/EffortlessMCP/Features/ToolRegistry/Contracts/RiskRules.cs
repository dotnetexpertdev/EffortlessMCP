using EffortlessMCP.Features.ApiSources.Contracts;

namespace EffortlessMCP.Features.ToolRegistry.Contracts;

public sealed record RiskReason(string Rule, string Evidence);
public sealed record RiskResult(string Risk, IReadOnlyList<RiskReason> Reasons);

/// <summary>Classifies an operation by fixed rules. Text in the document can raise the class and can never lower it.</summary>
public static class RiskRules
{
    private static readonly HashSet<string> Actions = ["delete", "cancel", "send", "remove", "create", "update", "approve", "reject", "execute", "run", "trigger", "start", "stop", "reset", "refund", "pay", "charge", "transfer", "submit", "publish", "unpublish", "activate", "deactivate", "disable", "enable", "purge", "void", "archive", "assign", "revoke", "restart", "invoke", "confirm", "close", "terminate", "logout", "wipe", "erase", "subscribe", "unsubscribe", "unlock", "lock", "ban", "kill", "clear", "destroy", "drop", "modify", "edit", "insert", "save", "write",
        "rotate", "refresh", "generate", "regenerate", "apply", "sync", "synchronize", "synchronise", "ack", "acknowledge", "pop", "dequeue", "enqueue", "commit", "rollback", "renew", "redeem", "add", "move", "retry", "resend", "accept", "decline", "claim", "increment", "decrement", "merge", "restore", "undo", "redo", "import", "upload", "register", "unregister", "suspend", "resume", "grant", "deny", "consume", "fulfill", "fulfil", "dispatch", "notify", "adjust", "replace", "reopen", "expire", "evict", "invalidate", "recalculate", "reindex", "rebuild", "provision", "reschedule", "seed", "force",
        "reboot", "shutdown", "poweroff", "receive", "flush", "allocate", "deallocate", "truncate", "withdraw", "freeze", "unfreeze", "unblock", "detach", "migrate", "promote", "demote", "overwrite", "spawn", "mint", "burn", "drain", "failover", "discard", "unassign", "unlink", "unshare", "reassign", "recreate", "reinstall", "uninstall", "deprovision", "decommission"];
    /// <summary>Actions that are also names of things, as in <c>getClaim</c>. After a reading word they count only behind "and", "then" or "or".</summary>
    private static readonly HashSet<string> AlsoThings = ["run", "import", "upload", "claim", "lock", "charge", "transfer", "refund", "update", "archive", "start", "stop", "close", "drop", "ban", "commit", "rollback", "grant", "restore", "merge", "seed", "force", "trigger", "edit", "sync", "refresh", "retry", "void", "burn", "drain", "mint", "failover", "add", "move", "write", "pop"];
    private static readonly HashSet<string> Joins = ["and", "then", "or", "n"];
    /// <summary>Inputs that choose what the call does. A value that is an action then matters more than the method.</summary>
    private static readonly HashSet<string> Chooses = ["action", "operation", "op", "command", "cmd", "method", "do", "mode", "verb", "task", "function", "func", "fn", "act"];
    /// <summary>Words that are also names of things. They count when they follow one item, as in <c>/orders/{id}/process</c>, or begin an operationId without a reading word.</summary>
    private static readonly HashSet<string> AfterItem = ["process", "schedule", "release", "book", "checkout", "issue", "set", "post", "put", "order", "ship", "mark", "flag", "pause", "test", "finalize", "finalise", "complete", "finish", "open", "sign", "reserve", "return", "vote", "like", "follow", "join", "leave", "copy", "clone", "export", "convert", "use", "hold", "capture", "settle", "verify", "validate", "enroll", "unenroll", "begin", "end", "abort", "launch", "deploy", "do", "make", "change", "switch", "toggle", "push", "pull", "touch", "bump", "requeue", "replay", "escalate", "bill", "invoice", "credit", "debit", "print", "email", "sms", "call", "ping"];
    /// <summary>Some servers let these replace the method, so a GET that carries one can delete.</summary>
    private static readonly HashSet<string> MethodOverride = new(StringComparer.OrdinalIgnoreCase) { "_method", "X-HTTP-Method-Override", "X-HTTP-Method", "X-Method-Override", "_httpmethod", "http_method", "httpMethod", "method_override", "methodOverride", "x-http-method" };
    private static readonly HashSet<string> Reads = ["get", "list", "find", "search", "read", "fetch", "count", "check", "view", "query", "show", "describe", "lookup", "exists"];
    private static readonly Dictionary<string, string> HighImpact = new(StringComparer.Ordinal)
    {
        ["payment"] = "payment", ["payments"] = "payment", ["pay"] = "payment", ["payout"] = "payment", ["payouts"] = "payment", ["charge"] = "payment", ["charges"] = "payment", ["transfer"] = "payment", ["transfers"] = "payment", ["withdraw"] = "payment", ["withdrawal"] = "payment", ["payroll"] = "payment",
        ["refund"] = "refund", ["refunds"] = "refund",
        ["user"] = "user administration", ["users"] = "user administration", ["account"] = "user administration", ["accounts"] = "user administration", ["admin"] = "user administration", ["password"] = "user administration", ["mfa"] = "user administration",
        ["role"] = "permission", ["roles"] = "permission", ["permission"] = "permission", ["permissions"] = "permission", ["grant"] = "permission", ["grants"] = "permission", ["acl"] = "permission", ["apikey"] = "permission", ["apikeys"] = "permission", ["key"] = "permission", ["keys"] = "permission", ["token"] = "permission", ["tokens"] = "permission",
        ["bulk"] = "bulk", ["batch"] = "bulk", ["all"] = "bulk", ["import"] = "bulk", ["mass"] = "bulk",
        ["purge"] = "irreversible", ["wipe"] = "irreversible", ["erase"] = "irreversible", ["destroy"] = "irreversible", ["terminate"] = "irreversible", ["void"] = "irreversible", ["delete"] = "irreversible", ["remove"] = "irreversible",
    };
    private static readonly string[] Irreversible = ["permanently", "irreversibl", "cannot be undone", "can not be undone", "can't be undone"];
    private static readonly HashSet<string> Personal = ["name", "firstname", "lastname", "fullname", "email", "phone", "mobile", "address", "street", "postcode", "zip", "dob", "birthdate", "dateofbirth", "ssn", "nationalid", "passport", "salary", "iban", "accountnumber", "taxid", "gender", "health"];

    public static bool IsPersonal(string word) => Personal.Contains(word);

    /// <summary>What follows an action when the whole is a thing, as in <c>getDeleteStatus</c>.</summary>
    private static readonly HashSet<string> Things = ["status", "state", "reason", "reasons", "option", "options", "setting", "settings", "date", "time", "url", "link", "meta", "metadata", "history", "log", "logs", "info", "details", "count", "template", "templates", "policy", "rules", "schema", "form", "type", "types"];
    private static readonly HashSet<string> Numbers = ["number", "sequence", "id", "code", "ticket", "invoice"];
    /// <summary>
    /// Every fixed text an input can have, also behind a reference, a combination or a list. Null when the schema is too much to look at.
    /// Each reference is followed once and the whole walk has a limit: a small document can otherwise ask for an endless amount of work.
    /// </summary>
    private static List<string>? Values(System.Text.Json.JsonElement root)
    {
        var all = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal); var next = new Stack<System.Text.Json.JsonElement>(); next.Push(root);
        for (var steps = 0; next.TryPop(out var schema); steps++)
        {
            if (steps > 2000 || next.Count > 10_000 || all.Count > 10_000) return null;
            if (schema.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
            all.AddRange(Own(schema));
            foreach (var k in new[] { "allOf", "anyOf", "oneOf" }) if (schema.TryGetProperty(k, out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array) foreach (var s in list.EnumerateArray()) next.Push(s);
            if (schema.TryGetProperty("items", out var items)) next.Push(items);
            if (!schema.TryGetProperty("$ref", out var r) || r.ValueKind != System.Text.Json.JsonValueKind.String || r.GetString() is not { } to || !to.StartsWith("#/", StringComparison.Ordinal) || !seen.Add(to)) continue;
            var at = root; var found = true; foreach (var part in to[2..].Split('/')) if (at.ValueKind == System.Text.Json.JsonValueKind.Object && at.TryGetProperty(Uri.UnescapeDataString(part).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal), out var step)) at = step; else { found = false; break; }
            if (found) next.Push(at);
        }
        return all;
    }
    private static IEnumerable<string> Own(System.Text.Json.JsonElement schema)
    {
        var all = schema.TryGetProperty("enum", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Array ? e.EnumerateArray().ToList() : []; if (schema.TryGetProperty("const", out var c)) all.Add(c); if (schema.TryGetProperty("default", out var d)) all.Add(d);
        return all.Where(v => v.ValueKind == System.Text.Json.JsonValueKind.String).Select(v => v.GetString()!);
    }

    public static RiskResult Classify(Operation op)
    {
        List<RiskReason> why = []; var rank = 1; var unknown = false;
        void Raise(int to, string rule, string evidence) { rank = Math.Max(rank, to); why.Add(new(rule, evidence)); }
        var words = op.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => !s.StartsWith('{')).SelectMany(s => Naming.Snake(s).Split('_')).Where(w => w.Length > 0).ToList();
        var id = Naming.Snake(op.OperationId ?? "").Split('_', StringSplitOptions.RemoveEmptyEntries).ToList();
        var text = $"{op.Summary} {op.Description}".ToLowerInvariant();

        if (op.Method == "GET")
        {
            why.Add(new("method", "GET is treated as a read"));
            foreach (var w in words.Where(Actions.Contains).Distinct()) { unknown = true; why.Add(new("action-word", $"The path contains the word '{w}', so this GET may change something")); }
            var segments = op.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 1 && segments[^2].Contains('{', StringComparison.Ordinal) && !segments[^1].Contains('{', StringComparison.Ordinal) && Naming.Snake(segments[^1]).Split('_')[0] is var last && AfterItem.Contains(last)) { unknown = true; why.Add(new("action-word", $"The path ends with '{last}' after one item, so this GET may change it")); }
            if (id.Count > 0 && AfterItem.Contains(id[0]) && !id.Any(Reads.Contains)) { unknown = true; why.Add(new("action-word", $"The operationId begins with '{id[0]}'")); }
            var verb = id.FirstOrDefault(w => Actions.Contains(w) || Reads.Contains(w));
            if (verb is not null && Actions.Contains(verb) && !words.Contains(verb)) { unknown = true; why.Add(new("action-word", $"The operationId contains the word '{verb}'")); }
            // The first word says "get", but a later one can still act, as in getAndDeleteMessage.
            for (var i = 1; i < id.Count; i++) if (id[i] != verb && Actions.Contains(id[i]) && !words.Contains(id[i]) && (Joins.Contains(id[i - 1]) || !AlsoThings.Contains(id[i]) && !(i < id.Count - 1 && Things.Contains(id[^1]))) || Joins.Contains(id[i - 1]) && AfterItem.Contains(id[i])) { unknown = true; why.Add(new("action-word", $"The operationId contains the word '{id[i]}'")); break; }
            if (id.IndexOf("next") is >= 0 and var n && id.Skip(n + 1).Any(Numbers.Contains)) { unknown = true; why.Add(new("action-word", "The operationId asks for a next number, and giving one out may use it up")); }
            foreach (var p in op.Parameters.Where(p => p.In is "query" or "header" or "path" && Naming.Snake(p.Name).Split('_').Any(Chooses.Contains)))
                if (Values(p.Schema) is not { } values) { unknown = true; why.Add(new("action-input", $"The input '{p.Name}' is described in too complicated a way to check")); }
                else if (values.Count == 0) { if (Naming.Snake(p.Name) is "action" or "operation" or "op" or "command" or "cmd") { unknown = true; why.Add(new("action-input", $"The input '{p.Name}' chooses what happens, and the document does not list its values")); } }
                else if (values.SelectMany(v => Naming.Snake(v).Split('_')).FirstOrDefault(Actions.Contains) is { } acts) { unknown = true; why.Add(new("action-input", $"The input '{p.Name}' can be '{acts}', so this GET may change something")); }
            var first = Naming.Snake(op.Summary ?? "").Split('_')[0].TrimEnd('s');
            if (Actions.Contains(first) || Actions.Contains(first + "e")) { unknown = true; why.Add(new("description", $"The summary begins with '{first}'")); }
            // "Deletes the message" says what it does. "Import status" does not, so words that are also things need the ending.
            var start = Naming.Snake(op.Description ?? "").Split('_', 3); var said = start[0]; var ofThings = start.Length > 1 && start[1] is "of" or "for" or "about" or "between" or "from" or "by"; var bare = said.TrimEnd('s');
            if (new[] { bare, bare + "e", bare.EndsWith('e') ? bare[..^1] : bare }.FirstOrDefault(Actions.Contains) is { } does && (said != bare && !ofThings || !AlsoThings.Contains(does))) { unknown = true; why.Add(new("description", $"The description begins with '{said}'")); }
        }
        else if (op.Method == "DELETE") Raise(3, "method", "DELETE removes data");
        else Raise(2, "method", $"{op.Method} can change data");

        if (op.Parameters.FirstOrDefault(p => MethodOverride.Contains(p.Name)) is { } swap) { if (op.Method == "GET") unknown = true; Raise(3, "method-override", $"The input '{swap.Name}' can replace the method, so one call could delete"); }

        var scopes = (op.Security ?? []).SelectMany(s => s.Schemes.Values).SelectMany(s => s).Distinct().ToList();
        if (op.Method == "GET" && scopes.Count > 0 && scopes.All(s => Naming.Snake(s).Split('_').Any(w => w is "write" or "admin" or "manage" or "delete"))) { unknown = true; why.Add(new("scope", $"It needs the scope '{scopes[0]}', which is not a read scope")); }
        if (op.Method != "GET")
        {
            foreach (var w in words.Concat(id).Distinct()) if (HighImpact.TryGetValue(w, out var kind)) Raise(3, kind, $"The word '{w}' suggests a {kind} action");
            if (op.Body is { } b && ApiSources.Contracts.Importer.TopType(b.Schema) == "array") Raise(3, "bulk", "The request body is a list, so one call can change many items");
        }
        foreach (var p in Irreversible) if (text.Contains(p, StringComparison.Ordinal)) { if (op.Method == "GET") { unknown = true; why.Add(new("description", $"The text says '{p}'")); } else Raise(3, "irreversible", $"The text says '{p}'"); }
        var personal = op.Responses.Where(r => r.Status.StartsWith('2') && r.Schema is not null).SelectMany(r => Importer.PropertyNames(r.Schema!.Value)).Where(n => Personal.Contains(n.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant())).Distinct().Take(8).ToList();
        if (personal.Count > 0) why.Add(new("personal-data", $"The answer contains personal fields: {string.Join(", ", personal)}"));
        return new(unknown ? Risk.Unknown : rank switch { 1 => Risk.ReadSensitive, 2 => Risk.Write, _ => Risk.HighImpact }, why);
    }
}
