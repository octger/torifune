using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Torifune.Core.Services.PostProcessing;
using static Torifune.ViewModels.ClipTimeInput;

namespace Torifune.ViewModels;

public sealed partial class ClipEditorViewModel(VideoClipService clips, string sourcePath) : ViewModelBase
{
    public string SourcePath { get; } = sourcePath;

    public string FileName => Path.GetFileName(SourcePath);

    public event EventHandler<string>? Exported;

    [ObservableProperty] private string startTimeText = "";
    [ObservableProperty] private string endTimeText = "";
    [ObservableProperty] private string message = "";
    [ObservableProperty] private double percent;

    partial void OnStartTimeTextChanged(string value) => StartTimeText = NormalizeTimeInput(value);
    partial void OnEndTimeTextChanged(string value) => EndTimeText = NormalizeTimeInput(value);

    public void MarkStart(double seconds) => StartTimeText = FormatClock(seconds);
    public void MarkEnd(double seconds) => EndTimeText = FormatClock(seconds);

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ExportAsync(CancellationToken ct)
    {
        Percent = 0;
        if (!TryParseTimeValue(StartTimeText, out var start, allowEmpty: true) ||
            !TryParseTimeValue(EndTimeText, out var end, allowEmpty: true))
        {
            Message = "時刻は HH:MM:SS 形式で入力してください。";
            return;
        }
        if (start is null && end is null || end.HasValue && (start ?? 0) >= end)
        {
            Message = "開始または終了を指定し、開始を終了より前にしてください。";
            return;
        }
        Message = "指定区間を再変換しています…";
        try
        {
            var output = await clips.ExportAsync(SourcePath, start, end,
                new Progress<double>(value => Percent = value), ct);
            Message = $"保存しました: {output}";
            Exported?.Invoke(this, output);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Message = "再変換を中止しました。元動画は変更されていません。";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException
            or UnauthorizedAccessException or TimeoutException or Win32Exception)
        {
            Message = $"再変換できませんでした: {ex.Message}";
        }
    }
}
