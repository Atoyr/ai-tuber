using System.Text.Json;

namespace Medoz.Studio.Live2D;

/// <summary>Locates only files explicitly referenced by a selected model manifest.</summary>
public sealed class Live2DAssets
{
    private const int MaxManifestBytes = 2 * 1024 * 1024;
    private const long MaxAssetBytes = 64 * 1024 * 1024;
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".moc3", ".png", ".json", ".wav", ".mp3", ".ogg" };
    private readonly string _root;
    private readonly Dictionary<string, string> _allowed;

    private Live2DAssets(string root, Dictionary<string, string> allowed, string manifestName)
    {
        _root = root;
        _allowed = allowed;
        ManifestName = manifestName;
    }

    public string ManifestName { get; }

    public static Live2DAssets Load(string manifestPath)
    {
        string manifest = Path.GetFullPath(manifestPath);
        if (!manifest.EndsWith(".model3.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected a .model3.json file.");
        string root = Path.GetDirectoryName(manifest)!;
        string name = Path.GetFileName(manifest);
        ValidateFile(root, name, MaxManifestBytes);
        using var json = JsonDocument.Parse(File.ReadAllBytes(manifest), new JsonDocumentOptions { MaxDepth = 32 });
        if (!json.RootElement.TryGetProperty("FileReferences", out var refs) || refs.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("FileReferences is missing.");
        var allowed = new Dictionary<string, string>(StringComparer.Ordinal) { [name] = manifest };
        CollectReferences(refs, root, allowed);
        return new Live2DAssets(root, allowed, name);
    }

    public string? Resolve(string relativePath)
    {
        if (!_allowed.TryGetValue(relativePath, out string? path)) return null;
        try { ValidateFile(_root, relativePath, path.EndsWith(".model3.json", StringComparison.OrdinalIgnoreCase) ? MaxManifestBytes : MaxAssetBytes); }
        catch (InvalidDataException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        return path;
    }

    private static void CollectReferences(JsonElement node, string root, Dictionary<string, string> allowed)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in node.EnumerateObject())
            {
                // Model names and motion group names are not file paths.
                if (property.NameEquals("Name")) continue;
                CollectReferences(property.Value, root, allowed);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray()) CollectReferences(item, root, allowed);
        else if (node.ValueKind == JsonValueKind.String)
        {
            string value = node.GetString()!;
            if (value.Length == 0) return;
            if (!Extensions.Contains(Path.GetExtension(value)))
                throw new InvalidDataException("Unsupported model resource type.");
            string full = ValidateFile(root, value, MaxAssetBytes);
            allowed[value] = full;
        }
    }

    private static string ValidateFile(string root, string relative, long maxBytes)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\\') || relative.Contains(':') ||
            relative.StartsWith('/') || relative.Split('/').Any(p => p is "" or "." or ".."))
            throw new InvalidDataException("Invalid model resource path.");
        for (string? dir = root; dir is not null; dir = Path.GetDirectoryName(dir))
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Model parent directories may not be links.");
        string current = root;
        // Do not follow links, including directory junctions in the relative path.
        foreach (string part in relative.Split('/'))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Model resources may not be links.");
        }
        var info = new FileInfo(current);
        if (!info.Exists || info.Length > maxBytes) throw new InvalidDataException("Model resource is missing or too large.");
        return current;
    }
}
