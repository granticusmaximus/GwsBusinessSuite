namespace GwsBusinessSuite.App;

// A button drawn entirely in its own colours (29-11-26, the SentinelGPT tab). This is a Mac-idiom app,
// so a plain Button is a native macOS push button: its bezel keeps its own height and colour inside
// the frame, and BackgroundColor and the border only show around it, as a box around a smaller
// button. FilledButtonHandler turns the bezel off, so the background fills the whole button.
// Since 04-12-26 MauiProgram gives every Button this handler, not only FilledButton.
public sealed class FilledButton : Button
{
}

#if MACCATALYST
public sealed class FilledButtonHandler : Microsoft.Maui.Handlers.ButtonHandler
{
    protected override UIKit.UIButton CreatePlatformView()
    {
        var button = base.CreatePlatformView();
        // The iPad behaviour: no Mac bezel, so MAUI's background, border and corner radius are the button.
        button.PreferredBehavioralStyle = UIKit.UIBehavioralStyle.Pad;
        return button;
    }
}
#endif
