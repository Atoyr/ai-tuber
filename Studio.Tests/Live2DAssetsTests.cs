using Medoz.Studio.Live2D;
using Xunit;

namespace Medoz.Studio.Tests;

public sealed class Live2DAssetsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aituber-live2d-" + Guid.NewGuid().ToString("N"));

    public Live2DAssetsTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void OnlyReferencedAssetsAreExposed()
    {
        File.WriteAllText(Path.Combine(_root, "avatar.model3.json"), """
            {"FileReferences":{"Moc":"avatar.moc3","Textures":["texture/face.png"],"Expressions":[{"Name":"joy","File":"joy.exp3.json"}]}}
            """);
        Directory.CreateDirectory(Path.Combine(_root, "texture"));
        foreach (var path in new[] { "avatar.moc3", "texture/face.png", "joy.exp3.json", "secret.json" })
            File.WriteAllText(Path.Combine(_root, path), "test");
        var assets = Live2DAssets.Load(Path.Combine(_root, "avatar.model3.json"));
        Assert.NotNull(assets.Resolve("avatar.model3.json"));
        Assert.NotNull(assets.Resolve("texture/face.png"));
        Assert.NotNull(assets.Resolve("joy.exp3.json"));
        Assert.Null(assets.Resolve("secret.json"));
        Assert.Null(assets.Resolve("../secret.json"));
    }

    [Theory]
    [InlineData("../secret.moc3")]
    [InlineData("https://example.com/model.moc3")]
    [InlineData("texture\\face.png")]
    public void RejectsEscapingReferences(string resource)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new { FileReferences = new { Moc = resource } });
        string file = Path.Combine(_root, "avatar.model3.json");
        File.WriteAllText(file, json);
        Assert.Throws<InvalidDataException>(() => Live2DAssets.Load(file));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
