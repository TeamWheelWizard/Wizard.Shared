using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace WheelWizard.WiiManagement.MiiManagement.Views.Editor;

internal static class ThemeColor
{
    public static Color Get(string name) => (Color)Application.Current!.FindResource(name)!;
}
