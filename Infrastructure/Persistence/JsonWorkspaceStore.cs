using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Autosampler.Infrastructure.Persistence;

public static class JsonWorkspaceStore
{
    private const int Version = 1;
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static void Write<T>(string path, string kind, string? profile, T data, int schema = Version)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(stream, new Document<T>(schema, kind, profile, data), Options);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public static T Read<T>(string path, string kind, string? profile) =>
        ReadVersioned<T>(path, kind, profile, Version).Data;

    public static (int Schema, T Data) ReadVersioned<T>(string path, string kind, string? profile, int latestSchema)
    {
        using var stream = File.OpenRead(path);
        var document = JsonSerializer.Deserialize<Document<T>>(stream, Options);
        if (document is null || document.Schema < Version || document.Schema > latestSchema ||
            document.Kind != kind || document.Data is null)
            throw new InvalidDataException("文件类型或版本不匹配。");
        if (document.Profile != profile)
            throw new InvalidDataException("文件使用了不同的仪器型号。");
        return (document.Schema, document.Data);
    }

    private sealed record Document<T>(int Schema, string Kind, string? Profile, T Data);
}
