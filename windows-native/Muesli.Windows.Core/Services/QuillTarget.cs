namespace Muesli.Windows.Services;

public sealed record QuillTarget(IntPtr Window, string Field, string SelectedText)
{
    public void RequireUnchanged(QuillTarget now)
    {
        RequireInFront(Window, now.Window);
        if (now.Field != Field || now.SelectedText != SelectedText)
            throw new QuillException("The text or the field you were in changed, so Quill pasted nothing. Select the text and try again.");
    }

    public static void RequireInFront(IntPtr expected, IntPtr inFront)
    {
        if (inFront != expected)
            throw new QuillException("You switched to another window, so Quill pasted nothing. Select the text and try again.");
    }
}
