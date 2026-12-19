using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

namespace SE2MiningScout.Game;

/// <summary>
/// Is the game's UI up yet? Ask this before the first use of <c>Dispatcher.UIThread</c> at startup.
///
/// Avalonia creates that dispatcher on first access and keeps it for the life of the process. Touch it
/// before the game has registered its own (AvaloniaApp.Initialize) and it is created with a do-nothing
/// implementation: nothing on the UI thread ever runs again and the main menu is a black screen.
/// This check only reads the application object, so it is safe at any time and from any thread.
/// </summary>
internal static class UiReady
{
    public static bool Check() =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow != null;
}
