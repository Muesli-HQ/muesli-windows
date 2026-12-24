namespace Muesli.Windows.Services.Shell;

public static class MeetingFolderNames
{
    public const string WholeLibrary = "All Meetings";
    public const string NewFolder = "New Folder";

    public static string? Problem(IReadOnlyList<PersistedMeetingFolder> folders, string? folderId, string? parentId, string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return "Enter a folder name.";
        if (string.Equals(trimmed, WholeLibrary, StringComparison.CurrentCultureIgnoreCase))
            return $"“{WholeLibrary}” is the name of the whole library.";
        if (!IsTaken(folders, folderId, parentId, trimmed)) return null;
        var parent = folders.FirstOrDefault(folder => folder.Id == parentId);
        return parent is null
            ? $"“{trimmed}” already exists at the top level."
            : $"“{trimmed}” already exists in “{parent.Name}”.";
    }

    public static string NextNewFolderName(IReadOnlyList<PersistedMeetingFolder> folders, string? parentId)
    {
        var name = NewFolder;
        for (var number = 2; IsTaken(folders, null, parentId, name); number++) name = $"{NewFolder} {number}";
        return name;
    }

    public static string DeletionMessage(int directMeetings) => directMeetings switch
    {
        <= 0 => "This folder will be permanently removed. Subfolders will be kept.",
        1 => "1 meeting in this folder will be moved to Unfiled. Subfolders will be kept.",
        _ => $"{directMeetings:N0} meetings in this folder will be moved to Unfiled. Subfolders will be kept."
    };

    private static bool IsTaken(IReadOnlyList<PersistedMeetingFolder> folders, string? folderId, string? parentId, string name) =>
        folders.Any(folder =>
            folder.Id != folderId &&
            (folder.ParentId ?? "") == (parentId ?? "") &&
            string.Equals(folder.Name, name, StringComparison.CurrentCultureIgnoreCase));
}
