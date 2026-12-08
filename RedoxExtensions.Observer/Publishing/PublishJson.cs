using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>Stable formatting and atomic writes, so git diffs show only real changes.</summary>
public static class PublishJson
{
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Render(JsonNode node) => node.ToJsonString(Indented) + "\n";

    public static string RenderLine(JsonNode node) => node.ToJsonString(Compact);

    /// <summary>Writes through a temp file and a rename, only when the content differs from what is there (line
    /// endings aside, so a CRLF checkout is not rewritten on every pass).  Returns true when it wrote.</summary>
    public static bool WriteIfChanged(string path, string content)
    {
        if (File.Exists(path))
        {
            string old;
            try { old = File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n"); }
            catch (IOException) { old = ""; }
            if (old == content) return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }

        return true;
    }
}
