using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EffortlessMCP.Features.ToolRegistry.Contracts;

namespace EffortlessMCP.Features.Guard.Contracts;

/// <summary>
/// Hides personal data and secrets in an answer before the AI sees it. It goes by the names of fields, and by the form of e-mail addresses. A field that is only called "name" is hidden inside a person, such as "owner", and not elsewhere.
/// Personal data under another name, or inside free text, stays visible.
/// </summary>
public static partial class Masker
{
    public const string Hidden = "[hidden]";
    private static readonly JsonSerializerOptions Deep = new() { MaxDepth = 256 };
    private static readonly HashSet<string> Words = ["email", "mail", "phone", "mobile", "telephone", "fax", "whatsapp", "street", "postcode", "zipcode", "dob", "birthdate", "birthday", "dateofbirth", "ssn", "nationalid", "passport", "aadhaar", "aadhar", "salary", "iban", "accountnumber", "bankaccount", "taxid", "gender", "firstname", "lastname", "middlename", "fullname", "surname", "password", "passwd", "secret", "apikey", "accesstoken", "refreshtoken", "otp", "pin", "cvv", "cvc", "cardnumber"];
    /// <summary>"address" alone is a place where somebody lives; "ip_address" and the like are not.</summary>
    private static readonly HashSet<string> Addresses = ["address", "addressline", "addressline1", "addressline2", "homeaddress", "billingaddress", "shippingaddress", "postaladdress", "mailingaddress", "deliveryaddress"];

    /// <summary>Before "name", or around it, these say that a person is meant. The name of a product stays visible.</summary>
    private static readonly HashSet<string> People = ["owner", "customer", "client", "contact", "user", "person", "employee", "member", "recipient", "sender", "author", "manager", "patient", "student", "teacher", "assignee", "applicant", "candidate", "buyer", "seller", "driver", "guest", "tenant", "taxpayer", "subscriber", "holder", "beneficiary", "guardian", "father", "mother", "spouse", "display", "given", "family", "maiden", "nick", "legal", "assigned", "created", "updated", "approved"];

    public static JsonElement Mask(JsonElement data, GuardSettings rules)
    {
        var also = (rules.MaskFields ?? []).Select(f => Naming.Snake(f)).ToHashSet(StringComparer.Ordinal);
        return JsonSerializer.SerializeToElement(Walk(data, rules.MaskPersonal, also, false), Deep);
    }

    public static string Text(string s, GuardSettings rules) => rules.MaskPersonal ? Email().Replace(s, Hidden) : s;

    private static JsonNode? Walk(JsonElement v, bool personal, HashSet<string> also, bool person)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Object:
                var o = new JsonObject();
                foreach (var p in v.EnumerateObject()) o[p.Name] = p.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False) && Hides(p.Name, personal, also, person) ? Hidden : Walk(p.Value, personal, also, personal && IsPerson(p.Name));
                return o;
            case JsonValueKind.Array: return new JsonArray([.. v.EnumerateArray().Select(x => Walk(x, personal, also, person))]);
            case JsonValueKind.String: var s = v.GetString()!; return personal && s.Contains('@', StringComparison.Ordinal) ? Email().Replace(s, Hidden) : JsonValue.Create(v);
            case JsonValueKind.Null: return null;
            default: return JsonValue.Create(v); // keeps the digits of a number as they came
        }
    }

    private static bool IsPerson(string name) { var w = Naming.Snake(name).Split('_', StringSplitOptions.RemoveEmptyEntries); return w.Any(x => People.Contains(x) || x.EndsWith('s') && People.Contains(x[..^1])); }
    private static bool Hides(string name, bool personal, HashSet<string> also, bool person)
    {
        var s = Naming.Snake(name); if (also.Contains(s)) return true; if (!personal) return false;
        var w = s.Split('_', StringSplitOptions.RemoveEmptyEntries); if (Addresses.Contains(string.Concat(w))) return true; if (w is [.., "name"] && (person && w.Length == 1 || w[..^1].Any(People.Contains))) return true;
        for (var i = 0; i < w.Length; i++) if (Words.Contains(w[i]) || i + 1 < w.Length && Words.Contains(w[i] + w[i + 1]) || i + 2 < w.Length && Words.Contains(w[i] + w[i + 1] + w[i + 2])) return true;
        return false;
    }
    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(\.[A-Za-z0-9\-]+)+", RegexOptions.NonBacktracking)] private static partial Regex Email();
}
