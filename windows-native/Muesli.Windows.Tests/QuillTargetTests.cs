using System.Runtime.InteropServices;
using System.Text;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class QuillTargetTests
{
    private static readonly QuillTarget Start = new(1, "42.7", "old text");

    [Fact]
    public void TheSameFieldWithTheSameSelectionMayBePastedInto() => Start.RequireUnchanged(new(1, "42.7", "old text"));

    [Theory]
    [InlineData(2, "42.7", "old text", "another window")]
    [InlineData(1, "42.8", "old text", "field")]
    [InlineData(1, "42.7", "", "field")]
    [InlineData(1, "42.7", "other text", "field")]
    public void AnythingElseStopsTheRewrite(int window, string field, string selected, string reason) =>
        Assert.Contains(reason, Assert.Throws<QuillException>(() => Start.RequireUnchanged(new(window, field, selected))).Message);

    [Theory]
    [InlineData("VisualStudioEditorOperationsLineCutCopyClipboardTag", "", true)]
    [InlineData("MSDEVLineSelect", "", true)]
    [InlineData("Chromium Web Custom MIME Data Format", "{\"version\":1,\"isFromEmptySelection\":true}", true)]
    [InlineData("Chromium Web Custom MIME Data Format", "{\"version\":1,\"isFromEmptySelection\":false}", false)]
    [InlineData("HTML Format", "\"isFromEmptySelection\":true", false)]
    public void AWholeLineCopiedWithNothingSelectedIsNotASelection(string format, string content, bool expected) =>
        Assert.Equal(expected, Win32ClipboardAdapter.IsLineCopiedWithoutSelection(
            new ClipboardSnapshot(new List<(uint, byte[])> { (RegisterClipboardFormat(format), Encoding.Unicode.GetBytes(content)) })));

    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string name);
}
