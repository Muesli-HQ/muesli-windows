using System.Text.RegularExpressions;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class ModelCatalogTextTests
{
    [Fact]
    public void Model_texts_are_for_people_on_windows()
    {
        Assert.All(TranscriptionModelCatalog.Models, model =>
        {
            Assert.EndsWith(".", model.Summary, StringComparison.Ordinal);
            Assert.DoesNotMatch(new Regex(@"macOS|\bMac\b|Apple|CoreML|Metal|INT8|ONNX", RegexOptions.IgnoreCase), $"{model.DisplayName} {model.Summary}");
        });
        Assert.Equal(TranscriptionModelCatalog.Models.Count,
            TranscriptionModelCatalog.Models.Select(model => model.PickerLabel).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
