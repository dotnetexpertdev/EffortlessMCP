using System.Reflection;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Modes;

public static class Product
{
    public static string Version { get; } = typeof(Product).Assembly.GetName().Version!.ToString(3);
    public static string Commit { get; } = typeof(Product).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+') is [_, var c, ..] ? c : "none";
    public static readonly string[] Revisions = ["2026-07-28", "2025-11-25", "2025-06-18"];

    /// <summary>The public root key that decides which configuration is genuine. A file may name one only in a Development or Proof environment, or on a company's own server.</summary>
    public static byte[] TrustRoot(string? file, string environment, bool own = false)
    {
        using var s = typeof(Product).Assembly.GetManifestResourceStream("trust-root.pub");
        if (s is not null) { using var r = new StreamReader(s); return Convert.FromBase64String(r.ReadToEnd().Trim()); }
        if (file is null) throw new CodedException("PREFLIGHT_FAILED", "This build has no trust root.", "Use a released build. In a Proof environment, name a root with --trust-root.");
        if (!own && !Env.IsProof(environment)) throw new CodedException("PREFLIGHT_FAILED", "--trust-root is allowed only in a Development or Proof environment.");
        return Convert.FromBase64String(File.ReadAllText(file).Trim());
    }
}
