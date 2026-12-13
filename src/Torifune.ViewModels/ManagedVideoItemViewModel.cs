using CommunityToolkit.Mvvm.ComponentModel;
using Torifune.Core.Services.VideoManagement;

namespace Torifune.ViewModels;

public sealed partial class ManagedVideoItemViewModel : ViewModelBase
{
    public ManagedVideoItemViewModel(ManagedVideoFile file)
    {
        FilePath = file.FilePath;
        FileName = file.FileName;
        FileSize = file.FileSize;
    }

    public string FilePath { get; }
    public string FileName { get; }
    public long FileSize { get; }
    public string FileSizeText => FileSize >= 1073741824
        ? $"{FileSize / 1073741824.0:F2} GB"
        : $"{FileSize / 1048576.0:F1} MB";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusColor))]
    private VideoManagementProcessingState? _state;

    [ObservableProperty]
    private string _statusText = "待機中";

    public string StatusColor => State switch
    {
        VideoManagementProcessingState.Processing => "#FF2C8FDB",
        VideoManagementProcessingState.Completed => "#FF1B8F4A",
        VideoManagementProcessingState.Failed => "#FFC7332D",
        _ => "#FF7A7A7A",
    };

    public void Update(VideoManagementProcessingState state, string message)
    {
        State = state;
        StatusText = message;
    }

    public void Reset()
    {
        State = null;
        StatusText = "待機中";
    }
}
