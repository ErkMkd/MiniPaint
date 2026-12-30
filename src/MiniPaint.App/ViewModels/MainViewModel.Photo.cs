using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using MiniPaint.App.Controls;
using MiniPaint.App.Logging;
using MiniPaint.Core.Document;
using MiniPaint.Core.Shapes;

namespace MiniPaint.App.ViewModels;

/// <summary>Photo tool: placing photos on the page, and how they are framed.</summary>
public partial class MainViewModel
{
    /// <summary>Outline and corners of the active photo's frame.</summary>
    public ShapeOptionsViewModel PhotoOptions { get; } = new(forPhotos: true);

    public bool ShowPhotoOptions => CurrentTool == CanvasTool.Photo && !IsTransforming;

    private Layer? ActivePhoto => ActiveWorkspace?.Document.ActiveLayer is { IsPhoto: true } layer ? layer : null;

    public bool HasActivePhoto => ActivePhoto is not null;

    private double PhotoZoom => ActivePhoto?.Shape!.Content.Photo!.Zoom ?? 1;

    public string PhotoZoomText => $"{PhotoZoom * 100:0}%";

    /// <summary>The zoom slider, 0 to 100: each step enlarges as much as the others.</summary>
    public double PhotoZoomPosition
    {
        get => 100 * Math.Log(PhotoZoom) / Math.Log(PhotoFill.MaxZoom);
        set
        {
            // The slider also reports the value it was just given.
            if (ActiveWorkspace is not { } ws || ActivePhoto is not { } layer || Math.Abs(value - PhotoZoomPosition) < 0.01) return;
            ws.SetPhotoFill(layer, p => p with { Zoom = Math.Pow(PhotoFill.MaxZoom, value / 100) });
        }
    }

    [RelayCommand]
    private void SetToolPhoto()
    {
        EndCanvasModes();
        CurrentTool = CanvasTool.Photo;
        SyncTransformUi();
    }

    [RelayCommand]
    private async Task PlacePhotoAsync()
    {
        if (ActiveWorkspace is null || await PickPhotoAsync("Place Photo") is not { } picked) return;
        SetToolPhoto();
        try
        {
            ActiveWorkspace?.PlacePhoto(picked.Photo, picked.Name);
        }
        catch (Exception ex)
        {
            AppLog.Error("Place Photo failed", ex);
            StatusText = "The photo could not be placed — see log";
        }
    }

    [RelayCommand]
    private async Task ReplacePhotoAsync()
    {
        if (ActivePhoto is null || await PickPhotoAsync("Replace Photo") is not { } picked) return;
        if (ActiveWorkspace is { } ws && ActivePhoto is { } layer)
            ws.ReplacePhoto(layer, picked.Photo);
    }

    private async Task<(Photo Photo, string Name)?> PickPhotoAsync(string title)
    {
        if (_window is null) return null;
        var files = await _window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            FileTypeFilter =
            [
                new FilePickerFileType("Images")
                {
                    Patterns = ["*.jpg", "*.jpeg", "*.png", "*.webp", "*.bmp", "*.gif", "*.iff", "*.ilbm", "*.lbm"]
                },
                new FilePickerFileType("All") { Patterns = ["*.*"] }
            ]
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return null;
        try
        {
            return (Photo.Open(path), Path.GetFileNameWithoutExtension(path));
        }
        catch (Exception ex)
        {
            AppLog.Error($"Failed to read photo {path}", ex);
            StatusText = $"{Path.GetFileName(path)} cannot be read: save it as JPEG or PNG first";
            return null;
        }
    }

    [RelayCommand]
    private void FramePhoto(PhotoFrame frame)
    {
        if (ActiveWorkspace is { } ws && ActivePhoto is { } layer)
            ws.SetPhotoFrame(layer, frame);
    }

    private void OnPhotoStyleEdited(ShapeStyle style)
    {
        if (ActiveWorkspace is { } ws && ActivePhoto is { } layer)
            ws.SetShapeStyle(layer, style);
    }

    /// <summary>Show the active photo in the options bar.</summary>
    private void SyncPhotoOptions()
    {
        if (CurrentTool != CanvasTool.Photo) return;
        if (ActiveWorkspace is { } ws)
            PhotoOptions.SetDpi(ws.Document.Dpi);
        if (ActivePhoto?.Shape is { } frame)
            PhotoOptions.Load(frame.Content.Kind, frame.Content.Style);
        OnPropertyChanged(nameof(HasActivePhoto));
        OnPropertyChanged(nameof(PhotoZoomPosition));
        OnPropertyChanged(nameof(PhotoZoomText));
    }

    private string DescribePhotoTool() => ActivePhoto is null
        ? "Place Photo... adds a photo · click a photo to change it"
        : "Drag: move · handles: resize (Shift: same proportions) · once zoomed in, the round handle: choose what shows";
}
