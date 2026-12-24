using System.IO;
using Autosampler.Domain.Methods;

namespace Autosampler.Infrastructure.Persistence;

public sealed class MethodLibraryStore(string directoryPath, string profileId)
{
    public const string FileExtension = ".ic-method.json";
    private const string Kind = "injection-method";

    public string DirectoryPath { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));

    public static MethodLibraryStore ForProfile(string profileId) => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IonAutosampler", "Methods", profileId), profileId);

    public IReadOnlyList<string> ListFiles()
    {
        try
        {
            return Directory.GetFiles(DirectoryPath, "*" + FileExtension)
                .OrderBy(File.GetLastWriteTimeUtc)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    public bool ContainsFile(string path) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), DirectoryPath, StringComparison.OrdinalIgnoreCase)
        && path.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase);

    public InjectorMethod Read(string path)
    {
        var method = JsonWorkspaceStore.Read<InjectorMethod>(path, Kind, profileId);
        Validate(method);
        return method;
    }

    public void Write(string path, InjectorMethod method)
    {
        Validate(method);
        JsonWorkspaceStore.Write(path, Kind, profileId, method);
    }

    public string Add(InjectorMethod method)
    {
        Directory.CreateDirectory(DirectoryPath);
        var path = Path.Combine(DirectoryPath, $"{Guid.NewGuid():N}{FileExtension}");
        Write(path, method);
        return path;
    }

    public void Archive(IEnumerable<string> paths)
    {
        var archive = Path.Combine(DirectoryPath, "removed");
        foreach (var path in paths.Where(ContainsFile))
        {
            Directory.CreateDirectory(archive);
            var destination = Path.Combine(archive, $"{Guid.NewGuid():N}{FileExtension}");
            try
            {
                File.Move(path, destination);
            }
            catch (FileNotFoundException)
            {
                // The library file may already have been removed.
            }
        }
    }

    public static void Validate(InjectorMethod method)
    {
        if (method.Id == Guid.Empty || string.IsNullOrWhiteSpace(method.Name))
            throw new InvalidDataException("请填写方法名称。");
        if (!Enum.IsDefined(method.Wash) || !Enum.IsDefined(method.Injection))
            throw new InvalidDataException("洗针模式或进样模式无效。");
        if (method.WashVolume < 0)
            throw new InvalidDataException("清洗体积须为大于或等于 0 的数值。");
        if (method.Injection == InjectionMode.FullLoop && (method.ExcessVolume is null or < 0))
            throw new InvalidDataException("满环模式下，过量体积须为大于或等于 0 的数值。");
        if (method.Injection != InjectionMode.FullLoop && method.ExcessVolume is not null)
            throw new InvalidDataException("过量体积仅用于满环模式。");
    }
}
