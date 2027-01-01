using System.Windows;
using WaterReminder.Controls;

namespace WaterReminder.Client;

internal partial class TimeWindow : Window
{
    public TimeSpan Time => TimeSpan.FromMinutes(Clock.Value);

    public TimeWindow(string title, DateTime initial)
    {
        InitializeComponent();
        Title = Heading.Text = title;
        Clock.Value = initial.Hour * 60 + initial.Minute;
        WindowEx.EnableDrag(this);
        WpfInterop.EnableKeyboard(this);
        DialogLayout.KeepOnScreen(this);
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        if (Clock.IsValid) DialogResult = true;
    }
}
