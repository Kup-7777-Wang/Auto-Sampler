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
        if (method.FindValidationError() is { } error)
            throw new InvalidDataException(error);
    }
}
