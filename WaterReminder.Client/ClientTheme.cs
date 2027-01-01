namespace WaterReminder.Client;

/// <summary>Loads the same light/dark dictionaries the original desktop window uses.</summary>
internal static class ClientTheme
{
    public static System.Windows.Controls.ContextMenu Menu()
    {
        var menu = new System.Windows.Controls.ContextMenu();
        menu.SetResourceReference(System.Windows.FrameworkElement.StyleProperty, "DrinkMenu");
        return menu;
    }

    public static void Ensure() => SharedTheme.Ensure();
}
