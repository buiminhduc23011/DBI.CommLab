using System.Windows;
using System.Windows.Controls;

namespace DBI.CommLab.UI;

// The final DockPanel child fills the remaining client area. Its old splitter preferences
// must never enlarge the measured size of the outer window during a resize.
public sealed class WorkspaceViewport : Decorator
{
    protected override Size MeasureOverride(Size constraint)
    {
        Child?.Measure(constraint);
        return default;
    }
}
