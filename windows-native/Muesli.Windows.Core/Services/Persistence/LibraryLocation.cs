using System.IO;

namespace Muesli.Windows.Services.Persistence;

/// <summary>
/// Which folder an installed app's library is in. There are two possible folders, always looked at in the
/// same order: the preferred one, and one beside it for a PC where something else already has that name.
/// <para>
/// A library that is already there is always chosen over creating one, in either folder, so it is found
/// again after a reinstall, also when something that is clearly not Muesli's has the other name. When the
/// folders do not give one clear answer there is none, and that includes a library beside a folder that may
/// be one too: the reason is reported and nothing is opened or created. Looking changes nothing.
/// </para>
/// </summary>
/// <param name="Directory">The library's folder, or where it will be created. With a problem, the folder the problem is about.</param>
/// <param name="Marker">The library's marker, or null when no library exists yet.</param>
/// <param name="Problem">What to tell the user when <paramref name="Outcome"/> is not ready.</param>
public sealed record LibraryLocation(string Directory, LibraryMarker? Marker, LibraryStartupOutcome Outcome = LibraryStartupOutcome.Ready, string Problem = "")
{
    private enum Content
    {
        /// <summary>Nothing is there, or an empty folder.</summary>
        Free,

        /// <summary>A Muesli library.</summary>
        Library,

        /// <summary>Something that is not Muesli's.</summary>
        SomethingElse,

        /// <summary>It may be a library, and nothing says so for certain.</summary>
        Unclear
    }

    /// <param name="Repairable">Whether the problem is a marker the user can restore, rather than a folder that cannot be read.</param>
    private sealed record Seen(string Directory, Content Content, LibraryMarker? Marker = null, string Problem = "", bool Repairable = false);

    public static string FallbackFor(string preferredDirectory) => preferredDirectory + " Library";

    public static LibraryLocation Find(string preferredDirectory)
    {
        var seen = new[] { preferredDirectory, FallbackFor(preferredDirectory) }.Select(LookAt).ToList();
        var libraries = seen.Where(item => item.Content == Content.Library).ToList();
        if (libraries.Count > 1)
        {
            return new(libraries[0].Directory, null, LibraryStartupOutcome.LocationAmbiguous,
                $"Muesli found two libraries, in {libraries[0].Directory} and in {libraries[1].Directory}, and cannot tell which one to use. " +
                "Nothing was changed. Move one of the folders somewhere else, then start Muesli again.");
        }

        // Before a library in the other folder is opened: this one may hold the newer history.
        if (seen.FirstOrDefault(item => item.Content == Content.Unclear) is { } unclear)
        {
            var otherwise = libraries is [var other] ? $"use the library in {other.Directory}" : "start with an empty library";
            return new(unclear.Directory, null, LibraryStartupOutcome.LocationAmbiguous, unclear.Repairable
                ? $"{unclear.Problem} Nothing was changed. Restore that file from a backup, or move the folder somewhere else to {otherwise}."
                : $"{unclear.Problem} Nothing was changed. Check that the folder can be opened, then start Muesli again.");
        }

        if (libraries is [var library])
        {
            return library.Marker is null
                ? new(library.Directory, null, LibraryStartupOutcome.DatabaseFromNewerBuild,
                    $"The library in {library.Directory} was written by a newer version of Muesli. It was not changed. Update Muesli to open it.")
                : new(library.Directory, library.Marker);
        }

        if (seen.FirstOrDefault(item => item.Content == Content.Free) is { } free) return new(free.Directory, null);

        return new(preferredDirectory, null, LibraryStartupOutcome.LocationInUse,
            $"Muesli keeps your library in {preferredDirectory} or {FallbackFor(preferredDirectory)}, and both names are used by something else. " +
            "Nothing was changed. Rename or move one of them, then start Muesli again.");
    }

    private static Seen LookAt(string directory)
    {
        try
        {
            if (LibraryFiles.AttributesOf(directory) is not { } attributes) return new(directory, Content.Free);
            if (!attributes.HasFlag(FileAttributes.Directory)) return new(directory, Content.SomethingElse);

            var reading = LibraryMarker.Read(directory);
            if (reading.Status is LibraryMarkerStatus.Valid or LibraryMarkerStatus.FromNewerBuild)
                return new(directory, Content.Library, reading.Marker);
            if (reading.Status == LibraryMarkerStatus.Invalid)
            {
                return new(directory, Content.Unclear, Repairable: true, Problem:
                    $"{directory} may be your Muesli library, but {LibraryMarker.FileName} in it is damaged, so Muesli cannot be sure.");
            }

            // A database without a marker is most likely a library that lost it. It is not taken over,
            // and it is not passed by either: starting an empty library here would look like lost history.
            var data = Path.Combine(directory, LibraryFiles.DataFolder);
            if (LibraryFiles.DatabaseCompanionNames.Prepend(PersistencePaths.DatabaseFileName)
                .Any(name => LibraryFiles.AttributesOf(Path.Combine(data, name)) is not null))
            {
                return new(directory, Content.Unclear, Repairable: true, Problem:
                    $"{directory} holds a Muesli database, but the file that marks it as your library, {LibraryMarker.FileName}, is missing.");
            }

            // For a link this also proves that its target can be reached: a library may be behind it.
            var empty = !System.IO.Directory.EnumerateFileSystemEntries(directory).Any();
            return new(directory, empty && !LibraryFiles.IsLink(attributes) ? Content.Free : Content.SomethingElse);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(directory, Content.Unclear, Problem:
                $"Muesli cannot look inside {directory}, which may be your library. {exception.Message}");
        }
    }
}
