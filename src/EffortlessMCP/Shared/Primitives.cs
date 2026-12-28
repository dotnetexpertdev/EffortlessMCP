using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EffortlessMCP.Shared;

/// <summary>A failure with a code from the error catalogue. The message is safe to show; it never holds secrets or raw backend text.</summary>
public sealed class CodedException(string code, string message, string? next = null, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
    public string? Next { get; } = next;
    public override string ToString() => $"{Code}: {Message}";
}

/// <summary>Public identifiers: a type prefix, 48 bits of time and 80 random bits, so they sort by creation and cannot be guessed.</summary>
public static class Ids
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public static string New(string prefix)
    {
        Span<byte> b = stackalloc byte[16];
        RandomNumberGenerator.Fill(b);
        var ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 5; i >= 0; i--) { b[i] = (byte)ms; ms >>= 8; }
        return $"{prefix}_{Base32(b)}";
    }

    /// <summary>Crockford base 32: no I, L, O or U, so it can be read aloud and typed.</summary>
    public static string Base32(ReadOnlySpan<byte> b)
    {
        var sb = new StringBuilder((b.Length * 8 + 4) / 5);
        int bits = 0, acc = 0;
        // Pad on the left so that 16 bytes give 26 characters in sort order.
        var pad = (5 - b.Length * 8 % 5) % 5;
        bits = pad;
        foreach (var x in b)
        {
            acc = (acc << 8) | x; bits += 8;
            while (bits >= 5) { bits -= 5; sb.Append(Alphabet[(acc >> bits) & 31]); acc &= (1 << bits) - 1; }
        }
        return sb.ToString();
    }
}

/// <summary>A value that must never be printed, logged or serialised.</summary>
[JsonConverter(typeof(SecretConverter))]
public sealed class Secret(string value) : IDisposable
{
    private string? _value = value;
    public string Reveal() => _value ?? throw new ObjectDisposedException(nameof(Secret));
    public override string ToString() => "[redacted]";
    public void Dispose() => _value = null;
    private sealed class SecretConverter : JsonConverter<Secret>
    {
        public override Secret Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => throw new NotSupportedException("Secrets are not read from JSON.");
        public override void Write(Utf8JsonWriter w, Secret v, JsonSerializerOptions o) => w.WriteStringValue("[redacted]");
    }
}

public static class JsonText
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 256,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>For signed and stored data: an unknown or missing field is an error, never ignored. An empty field is therefore written as null.</summary>
    public static readonly JsonSerializerOptions Strict = new(Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
    };

    public static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Web);

    /// <summary>The value at a JSON Pointer, or null.</summary>
    public static JsonElement? At(JsonElement e, string pointer)
    {
        foreach (var raw in pointer.Split('/').Skip(1))
        {
            var part = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(part, out var n)) e = n;
            else if (e.ValueKind == JsonValueKind.Array && int.TryParse(part, out var i) && i >= 0 && i < e.GetArrayLength()) e = e[i];
            else return null;
        }
        return e;
    }
    /// <summary>A place inside a JSON value, such as <c>/items/0/id</c>. The empty text, which means the whole value, is not accepted.</summary>
    public static bool IsPointer(string s) => s.Length is > 1 and <= 200 && s[0] == '/' && !s.Any(char.IsControl) && !System.Text.RegularExpressions.Regex.IsMatch(s, "~(?![01])");

    /// <summary>Sorted keys, original number text, no spaces. The same content gives the same bytes on every platform.</summary>
    public static byte[] Canonical(JsonElement e)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = 256 })) Write(w, e);
        return buffer.WrittenSpan.ToArray();
    }

    private static void Write(Utf8JsonWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)) { w.WritePropertyName(p.Name); Write(w, p.Value); }
                w.WriteEndObject(); break;
            case JsonValueKind.Array:
                w.WriteStartArray(); foreach (var x in e.EnumerateArray()) Write(w, x); w.WriteEndArray(); break;
            case JsonValueKind.String: w.WriteStringValue(e.GetString()); break;
            case JsonValueKind.Number: w.WriteRawValue(e.GetRawText(), skipInputValidation: true); break;
            default: e.WriteTo(w); break;
        }
    }

    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string CanonicalHash<T>(T value) => Hash(Canonical(Element(value)));
}

public static class B64
{
    public static string Encode(ReadOnlySpan<byte> b) => Base64Url.EncodeToString(b);
    public static byte[] Decode(ReadOnlySpan<char> s) => Base64Url.DecodeFromChars(s);
}

/// <summary>Write under a temporary name in the same directory, flush to disk, then rename. A reader sees the whole old or the whole new file.</summary>
public static class AtomicFile
{
    /// <summary>Test hook: called before each file operation so that a fault test can stop the process there.</summary>
    internal static Action<int>? Step { get; set; }

    public static void Write(string path, ReadOnlySpan<byte> bytes)
    {
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            Step?.Invoke(1);
            var o = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) o.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var f = new FileStream(tmp, o))
            {
                f.Write(bytes[..(bytes.Length / 2)]); Step?.Invoke(2);
                f.Write(bytes[(bytes.Length / 2)..]); Step?.Invoke(3);
                f.Flush(flushToDisk: true); Step?.Invoke(4);
            }
            File.Move(tmp, path, overwrite: true); Step?.Invoke(5);
        }
        catch { try { File.Delete(tmp); } catch (IOException) { /* the original failure matters more */ } throw; }
    }
    public static void Write(string path, string text) => Write(path, Encoding.UTF8.GetBytes(text));
}

public static class Env
{
    /// <summary>Development and Proof permit a bootstrap operator, local fixtures and a trust root from a file. Nothing else does.</summary>
    public static bool IsProof(string name) => name is "Development" or "Proof";
}
