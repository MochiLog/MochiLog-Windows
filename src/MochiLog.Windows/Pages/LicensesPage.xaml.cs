using Microsoft.UI.Xaml.Controls;
using MochiLog_Windows.Services;

namespace MochiLog_Windows.Pages;

public sealed partial class LicensesPage : Page
{
    private static readonly string[] AllowedExtensions = [".txt", ".md", ""];
    private string[] _documents = [];
    private bool _loaded;
    private int _selectionGeneration;

    public LicensesPage()
    {
        InitializeComponent();
        PageTitle.Text = UiText.Get("win_license");
        Loaded += (_, _) =>
        {
            _loaded = true;
            _ = LoadDocumentsAsync();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _selectionGeneration++;
        };
    }

    /// <summary>ライセンスファイル一覧のディレクトリ走査をバックグラウンドで実行する。</summary>
    private async Task LoadDocumentsAsync()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Licenses");
        var (documents, labels) = await Task.Run(() =>
        {
            var found = Directory.Exists(root)
                ? Directory
                    .EnumerateFiles(root, "*", SearchOption.AllDirectories)
                    .Where(path =>
                        AllowedExtensions.Contains(
                            Path.GetExtension(path),
                            StringComparer.OrdinalIgnoreCase
                        )
                        || Path.GetFileName(path)
                            .StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase)
                        || Path.GetFileName(path)
                            .StartsWith("NOTICE", StringComparison.OrdinalIgnoreCase)
                    )
                    .OrderBy(path =>
                        Path.GetFileName(path)
                            .Contains("MochiLog", StringComparison.OrdinalIgnoreCase)
                            ? 0
                            : 1
                    )
                    .ThenBy(
                        path => Path.GetRelativePath(root, path),
                        StringComparer.CurrentCulture
                    )
                    .ToArray()
                : [];
            var relative = found.Select(path => Path.GetRelativePath(root, path)).ToArray();
            return (found, relative);
        });
        if (!_loaded)
            return;
        _documents = documents;
        DocumentList.ItemsSource = labels;
        if (_documents.Length > 0)
            DocumentList.SelectedIndex = 0;
        else
            DocumentText.Text = UiText.Get("win_license_missing");
    }

    private async void DocumentChanged(object sender, SelectionChangedEventArgs args)
    {
        var index = DocumentList.SelectedIndex;
        if (index < 0 || index >= _documents.Length)
            return;
        var generation = ++_selectionGeneration;
        var target = _documents[index];
        try
        {
            var text = await File.ReadAllTextAsync(target);
            if (_loaded && generation == _selectionGeneration)
                DocumentText.Text = text;
        }
        catch (Exception error)
        {
            if (_loaded && generation == _selectionGeneration)
                DocumentText.Text = error.Message;
        }
    }
}
