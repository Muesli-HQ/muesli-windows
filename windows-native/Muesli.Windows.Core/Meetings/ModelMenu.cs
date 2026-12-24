namespace Muesli.Windows.Services;

public static class ModelMenu
{
    public static bool IsPreset(IReadOnlyList<SummaryModelPreset> presets, string? model) =>
        string.IsNullOrWhiteSpace(model) || presets.Any(preset => Same(preset.Id, model));

    public static IReadOnlyList<SummaryModelPreset> WithSaved(IReadOnlyList<SummaryModelPreset> presets, string? saved) =>
        IsPreset(presets, saved) ? presets : [.. presets, new SummaryModelPreset(saved!.Trim(), $"Custom: {saved.Trim()}")];

    public static string SelectedId(IReadOnlyList<SummaryModelPreset> presets, string? saved) =>
        string.IsNullOrWhiteSpace(saved)
            ? presets[0].Id
            : presets.FirstOrDefault(preset => Same(preset.Id, saved))?.Id ?? saved.Trim();

    public static string CustomText(IReadOnlyList<SummaryModelPreset> presets, string? saved) =>
        IsPreset(presets, saved) ? "" : saved!.Trim();

    public static string AfterCustomEdit(IReadOnlyList<SummaryModelPreset> presets, string? saved, string typed)
    {
        var custom = typed.Trim();
        if (custom.Length > 0) return SelectedId(presets, custom);
        return IsPreset(presets, saved) ? saved?.Trim() ?? "" : "";
    }

    private static bool Same(string preset, string? model) => preset.Equals(model?.Trim(), StringComparison.OrdinalIgnoreCase);
}
