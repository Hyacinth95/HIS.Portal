using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HIS.Portal.Host.Navigation;

public partial class WorkspaceView : UserControl
{
    public WorkspaceView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// The guide page's only action. The shell attaches its real diagnostics route; the view
    /// itself never constructs a page or bypasses the host navigation service.
    /// </summary>
    public event EventHandler? OpenDiagnosticsRequested;

    private void OnOpenDiagnosticsClick(object? sender, RoutedEventArgs e)
    {
        OpenDiagnosticsRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }
}
