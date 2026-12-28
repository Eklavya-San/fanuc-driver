using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FanucStudio.Desktop.ViewModels;

namespace FanucStudio.Desktop.Views;

public partial class LogsSettingsView : UserControl
{
    public LogsSettingsView() => InitializeComponent();

    private async void OnCopyLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LogsSettingsViewModel vm)
            return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(vm.GetVisibleConsoleText());
            vm.StatusMessage = "Copied visible console lines to clipboard.";
        }
    }

    private async void OnExportDiagnosticsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LogsSettingsViewModel vm)
            return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
            return;

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Redacted Diagnostics Bundle",
            SuggestedFileName = $"fanuc-diagnostics-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip",
            DefaultExtension = "zip",
            FileTypeChoices = [new FilePickerFileType("ZIP Archive") { Patterns = ["*.zip"] }]
        });

        if (file is null)
            return;

        try
        {
            var localPath = file.TryGetLocalPath();
            if (string.IsNullOrEmpty(localPath))
            {
                vm.StatusMessage = "Export requires a local filesystem destination.";
                return;
            }

            vm.ExportRedactedZip(localPath);
        }
        catch (Exception ex)
        {
            vm.StatusMessage = $"Diagnostics export failed: {ex.Message}";
        }
    }
}
