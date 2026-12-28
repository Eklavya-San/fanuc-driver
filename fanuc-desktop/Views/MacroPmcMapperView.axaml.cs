using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FanucStudio.Desktop.ViewModels;

namespace FanucStudio.Desktop.Views;

public partial class MacroPmcMapperView : UserControl
{
    public MacroPmcMapperView() => InitializeComponent();

    private async void OnImportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MacroPmcMapperViewModel vm)
            return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
            return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = vm.SelectedTabIndex == 0 ? "Import PMC CSV" : "Import Macro CSV",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
        });

        if (files.Count == 0)
            return;

        try
        {
            await using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            var csv = await reader.ReadToEndAsync();
            if (vm.SelectedTabIndex == 0)
                vm.ImportPmcCsv(csv);
            else
                vm.ImportMacroCsv(csv);
        }
        catch (Exception ex)
        {
            vm.StatusMessage = $"CSV import failed: {ex.Message}";
        }
    }

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MacroPmcMapperViewModel vm)
            return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
            return;

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = vm.SelectedTabIndex == 0 ? "Export PMC CSV" : "Export Macro CSV",
            SuggestedFileName = vm.SelectedTabIndex == 0 ? "pmc-map.csv" : "macro-map.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
        });

        if (file is null)
            return;

        try
        {
            var csv = vm.SelectedTabIndex == 0 ? vm.ExportPmcCsv() : vm.ExportMacroCsv();
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(csv);
            vm.StatusMessage = $"Exported CSV to {file.Name}.";
        }
        catch (Exception ex)
        {
            vm.StatusMessage = $"CSV export failed: {ex.Message}";
        }
    }
}
