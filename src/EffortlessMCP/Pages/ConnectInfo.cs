using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace EffortlessMCP.Pages;

/// <summary>What someone needs to connect an AI application. Holds the key, so it is shown once and never stored.</summary>
/// <param name="Seen">Page that says whether an application has connected, or null.</param>
public sealed record ConnectInfo(string Name, string Address, string Key, string? Example, string? Seen)
{
    private static readonly JsonSerializerOptions Tidy = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private Dictionary<string, object> Server(bool type) { var s = new Dictionary<string, object>(); if (type) s["type"] = "http"; s["url"] = Address; s["headers"] = new Dictionary<string, string> { ["Authorization"] = $"Bearer {Key}" }; return s; }
    private string File(string root) => JsonSerializer.Serialize(new Dictionary<string, object> { [root] = new Dictionary<string, object> { [Name] = Server(true) } }, Tidy);
    public string Claude => $"claude mcp add --transport http {Name} {Address} --header \"Authorization: Bearer {Key}\"";
    public string Cursor => File("mcpServers");
    public string Code => File("servers");
    public string CursorLink => $"cursor://anysphere.cursor-deeplink/mcp/install?name={Uri.EscapeDataString(Name)}&config={Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Server(false)))))}";
    public string CodeLink { get { var s = Server(true); s["name"] = Name; return "vscode:mcp/install?" + Uri.EscapeDataString(JsonSerializer.Serialize(s)); } }
}
