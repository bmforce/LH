using System.Text;
using AsuLogHandler.Services;
using AsuLogsHandler.Common;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace AsuLogHandler.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly LogHandlerService _logHandlerService = new();
    private string[] _files = [];
    private ReplacementParameter[] _previewParameters = [];
    private readonly Dictionary<string, MatchesResult> _matchesResults = new(StringComparer.Ordinal);

    public ReplacementParameterSettings ReplacementParameterSettings { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        Closed += (_, _) => ClearPreview();
    }

    private async void ChooseFiles(object? sender, RoutedEventArgs args) =>
        await RunAsync(async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Выберите файлы журналов",
                AllowMultiple = true
            });
            if (files.Count == 0)
                return;

            var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
            if (paths.Length != files.Count)
                Status.Text = "Для обработки доступны только локальные файлы.";

            _files = paths;
            var names = string.Join(", ", _files.Select(Path.GetFileName));
            SelectedFiles.Text = _files.Length == 0 ? "Файлы не выбраны" : names;
            ToolTip.SetTip(SelectedFiles, _files.Length == 0 ? null : names);
            ClearPreview();
            ShowSummary("Результат", "Включите параметры замены и выберите действие.");
        });

    private void AddReplacementParameterOption(object? sender, RoutedEventArgs args) =>
        ReplacementParameterSettings.Options.Add(new ReplacementParameterOption { CanRemove = true });

    private void RemoveReplacementParameterOption(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ReplacementParameterOption { CanRemove: true } option })
            ReplacementParameterSettings.Options.Remove(option);
    }

    private async void Preview(object? sender, RoutedEventArgs args) =>
        await RunAsync(async () =>
        {
            var request = CreateRequest();
            if (request is null)
                return;

            SetProgress("Подготовка предпросмотра…");
            ClearPreview();
            ShowSummary("Предпросмотр", "");
            foreach (var file in _files.Distinct(StringComparer.Ordinal))
            {
                var preview = await Task.Run(() => _logHandlerService.FileProcessingPreview(file, request));
                if (!IsVisible)
                {
                    preview.Dispose();
                    return;
                }
                _matchesResults[file] = preview;
            }

            _previewParameters = request.Parameters.ToArray();
            var pairs = _matchesResults.SelectMany(entry => entry.Value.ReplacementPair
                .Select(pair => new PreviewRow(pair, entry.Key, _files.Length > 1))).ToArray();
            ShowSummary("Предпросмотр", "Совпадений для выбранных правил нет.");
            PreviewList.ItemsSource = pairs;
            PreviewList.IsVisible = pairs.Length > 0;
            Summary.IsVisible = pairs.Length == 0;
        });

    private async void Process(object? sender, RoutedEventArgs args) =>
        await RunAsync(async () =>
        {
            var request = CreateRequest();
            if (request is null)
                return;

            var usePreview = _previewParameters.Length > 0;
            if (usePreview && !_previewParameters.SequenceEqual(request.Parameters))
            {
                Status.Text = "Параметры замены изменились. Обновите предпросмотр.";
                return;
            }

            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Выберите папку для обработанных файлов"
            });
            if (folders.Count == 0)
                return;

            var directory = folders[0].TryGetLocalPath();
            if (directory is null)
            {
                Status.Text = "Выберите локальную папку.";
                return;
            }

            SetProgress("Обработка файлов…");
            request.OutputDirectory = directory;
            var report = new StringBuilder();
            var result = new LogHandlerResult();

            foreach (var file in _files)
            {
                if (report.Length > 0)
                    report.AppendLine().AppendLine();
                try
                {
                    var matchesResult = usePreview ? _matchesResults.GetValueOrDefault(file) : null;
                    var fileResult = await Task.Run(() => _logHandlerService.FileProcessing(file, request, matchesResult));
                    result.FileResults.Add(fileResult);
                    report.AppendLine(fileResult.FileName).Append(Path.Combine(directory, fileResult.TempFileName));
                    if (fileResult.ReplacementSummary.Count == 0)
                        report.AppendLine().Append("Значений для замены нет.");
                    foreach (var group in fileResult.ReplacementSummary.GroupBy(item => item.FileName))
                    {
                        if (!string.IsNullOrWhiteSpace(group.Key) && group.Key != fileResult.FileName)
                            report.AppendLine().Append(group.Key);

                        foreach (var item in group)
                            report.AppendLine().Append($"Замена {item.OldValue} на {item.NewValue} — {item.Count} вхождений");
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or InvalidDataException or ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException)
                {
                    report.AppendLine(Path.GetFileName(file)).Append("Ошибка обработки. ").Append(exception.Message);
                }
            }

            ClearPreview();
            ShowSummary("Результат", report.ToString());
            Status.Text = result.FileResults.Count == _files.Length
                ? "Обработанные файлы сохранены."
                : "При обработке возникли ошибки.";
        });

    private LogHandlerRequest? CreateRequest()
    {
        var request = new LogHandlerRequest();
        request.Parameters.AddRange(ReplacementParameterSettings.Options.Where(option => option.Enabled)
            .Select(option => new ReplacementParameter
            {
                Pattern = option.Pattern,
                Value = option.Value,
                Filter = option.Filter,
                IgnoreCase = option.IgnoreCase
            }));

        if (_files.Length != 0 && request.Parameters.Count != 0)
            return request;

        Status.Text = "Выберите файлы и включите хотя бы один параметр замены.";
        return null;
    }

    private void ClearPreview()
    {
        foreach (var preview in _matchesResults.Values)
            preview.Dispose();
        _matchesResults.Clear();
        _previewParameters = [];
        PreviewList.ItemsSource = null;
    }

    private void ShowSummary(string heading, string message)
    {
        ResultHeading.Text = heading;
        Summary.Text = message;
        Summary.IsVisible = true;
        PreviewList.IsVisible = false;
    }

    private void SetProgress(string message)
    {
        ProgressMessage.Text = message;
        ProgressOverlay.IsVisible = true;
    }

    private async Task RunAsync(Func<Task> action)
    {
        Workspace.IsEnabled = false;
        Status.Text = "";
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            ClearPreview();
            Status.Text = $"Ошибка. {exception.Message}";
        }
        finally
        {
            ProgressOverlay.IsVisible = false;
            Workspace.IsEnabled = true;
        }
    }
}

public sealed record PreviewRow(ReplacementPair Pair, string FilePath, bool ShowFileName)
{
    public string FileName => Path.GetFileName(FilePath);
}
