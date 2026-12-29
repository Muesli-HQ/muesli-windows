using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services.Persistence;

public enum LibraryState
{
    /// <summary>Muesli's folder, holding no history yet: a new library, or one the user deleted.</summary>
    Empty,

    /// <summary>The folder is a library, and its database must be there.</summary>
    Ready,

    /// <summary>The user confirmed deleting the library and the deletion has not finished.</summary>
    Erasing
}

/// <summary>
/// The small file that says a folder is a Muesli library, and which one. It is the only thing that makes
/// a folder Muesli's: nothing is created in, opened from or deleted from a folder without it. Every field
/// must be there and valid, because a file that is only partly right proves nothing.
/// </summary>
public sealed record LibraryMarker(string LibraryId, LibraryState State)
{
    public const string FileName = "muesli-library.json";
    public const int CurrentFormat = 1;
    private const string Kind = "muesli-library";
    private const string About = "Muesli for Windows keeps its library in this folder. Do not edit or remove this file.";

    public static LibraryMarker New() => new(Guid.NewGuid().ToString("N"), LibraryState.Empty);

    public static string PathIn(string directory) => Path.Combine(directory, FileName);

    /// <summary>
    /// Reads the marker in a folder. A missing one is reported as such; one that cannot be read because of
    /// access or sharing throws, because "cannot tell" must not become "not a library".
    /// </summary>
    public static LibraryMarkerReading Read(string directory)
    {
        var path = PathIn(directory);
        if (LibraryFiles.AttributesOf(path) is not { } attributes) return new(LibraryMarkerStatus.Missing);
        if (attributes.HasFlag(FileAttributes.Directory) || LibraryFiles.IsLink(attributes)) return new(LibraryMarkerStatus.Invalid);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "kind") != Kind ||
                !root.TryGetProperty("format", out var number) || number.ValueKind != JsonValueKind.Number ||
                !number.TryGetInt32(out var format) || format < 1 ||
                Text(root, "libraryId") is not { } id || !Regex.IsMatch(id, @"\A[0-9a-f]{32}\z"))
            {
                return new(LibraryMarkerStatus.Invalid);
            }

            if (format > CurrentFormat) return new(LibraryMarkerStatus.FromNewerBuild);
            LibraryState? state = Text(root, "state") switch
            {
                nameof(LibraryState.Empty) => LibraryState.Empty,
                nameof(LibraryState.Ready) => LibraryState.Ready,
                nameof(LibraryState.Erasing) => LibraryState.Erasing,
                _ => null
            };
            return state is { } known
                ? new(LibraryMarkerStatus.Valid, new LibraryMarker(id, known))
                : new(LibraryMarkerStatus.Invalid);
        }
        catch (JsonException)
        {
            return new(LibraryMarkerStatus.Invalid);
        }
    }

    /// <summary>Marks a folder that has no marker. Fails rather than replace one.</summary>
    public void WriteNew(string directory) => Write(directory, replace: false);

    /// <summary>Replaces the marker as one step, so a crash leaves either the old one or the new one.</summary>
    public void Write(string directory) => Write(directory, replace: true);

    private void Write(string directory, bool replace)
    {
        var path = PathIn(directory);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(
            new { about = About, kind = Kind, format = CurrentFormat, libraryId = LibraryId, state = State.ToString() },
            new JsonSerializerOptions { WriteIndented = true });
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(json));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: replace);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

public enum LibraryMarkerStatus
{
    Missing,
    Valid,
    Invalid,
    FromNewerBuild
}

public sealed record LibraryMarkerReading(LibraryMarkerStatus Status, LibraryMarker? Marker = null);
