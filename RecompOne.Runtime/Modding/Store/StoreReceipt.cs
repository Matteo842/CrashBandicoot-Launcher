using System.Text.Json;
using System.Text.Json.Serialization;

namespace RecompOne.Runtime.Modding.Store;

/// <summary><c>mods/.store/&lt;id&gt;.json</c>: proof the store installed <c>mods/&lt;id&gt;/</c>.</summary>
public sealed class StoreReceipt
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("indexUrl")] public string IndexUrl { get; set; } = "";
    [JsonPropertyName("folder")] public string Folder { get; set; } = "";
    [JsonPropertyName("installedUtc")] public DateTime InstalledUtc { get; set; }

    static readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    internal static string PathFor(string storeDir, string id) => Path.Combine(storeDir, id + ".json");

    internal static StoreReceipt? Load(string storeDir, string id)
    {
        try
        {
            var p = PathFor(storeDir, id);
            if (!File.Exists(p)) return null;
            var r = JsonSerializer.Deserialize<StoreReceipt>(File.ReadAllText(p));
            return r != null && string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase) ? r : null;
        }
        catch { return null; }
    }

    internal void Save(string storeDir)
    {
        Directory.CreateDirectory(storeDir);
        var p = PathFor(storeDir, Id);
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, _json));
        File.Move(tmp, p, overwrite: true);
    }
}
