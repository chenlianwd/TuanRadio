using System.Linq;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace AIRadio.Desktop.Views;

/// <summary>
/// Shared file picker logic for importing audio files.
/// </summary>
public static class FilePickerHelper
{
    public static async Task<string[]> PickAudioFilesAsync(TopLevel topLevel)
    {
        var audioFilter = new FilePickerFileType(AppLanguage.T("音频文件", "Audio files"))
        {
            Patterns = ["*.mp3", "*.flac", "*.wav", "*.ogg", "*.m4a", "*.wma", "*.aac"]
        };

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = AppLanguage.T("选择音频文件", "Select audio files"),
            AllowMultiple = true,
            FileTypeFilter = [audioFilter]
        });

        return files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .ToArray();
    }

    public static async Task<string?> PickAudioFolderAsync(TopLevel topLevel)
    {
        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = AppLanguage.T("选择本地音乐文件夹", "Select a local music folder"),
            AllowMultiple = false
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<string?> PickImageFileAsync(TopLevel topLevel, string? title = null)
    {
        var imageFilter = new FilePickerFileType(AppLanguage.T("图片文件", "Image files"))
        {
            Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"]
        };

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title ?? AppLanguage.T("选择头像图片", "Select avatar image"),
            AllowMultiple = false,
            FileTypeFilter = [imageFilter]
        });

        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<string?> PickReferenceAudioFileAsync(TopLevel topLevel)
    {
        var audioFilter = new FilePickerFileType(AppLanguage.T("参考音频文件", "Reference audio files"))
        {
            Patterns = ["*.wav", "*.mp3", "*.flac", "*.ogg"]
        };

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = AppLanguage.T("选择参考音频文件", "Select reference audio file"),
            AllowMultiple = false,
            FileTypeFilter = [audioFilter]
        });

        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<string?> PickCharacterCardToImportAsync(TopLevel topLevel)
    {
        var cardFilter = new FilePickerFileType(AppLanguage.T("TuanRadio 角色卡 (.trdj)", "TuanRadio character card (.trdj)"))
        {
            Patterns = ["*.trdj", "*.zip"]
        };

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = AppLanguage.T("导入角色卡", "Import character card"),
            AllowMultiple = false,
            FileTypeFilter = [cardFilter]
        });

        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<string?> PickCharacterCardExportPathAsync(TopLevel topLevel, string suggestedName)
    {
        var safeName = string.IsNullOrWhiteSpace(suggestedName) ? "custom-dj" : suggestedName.Trim();
        foreach (var ch in System.IO.Path.GetInvalidFileNameChars())
            safeName = safeName.Replace(ch, '_');

        var cardFilter = new FilePickerFileType(AppLanguage.T("TuanRadio 角色卡 (.trdj)", "TuanRadio character card (.trdj)"))
        {
            Patterns = ["*.trdj"]
        };

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = AppLanguage.T("导出角色卡", "Export character card"),
            SuggestedFileName = safeName,
            DefaultExtension = "trdj",
            FileTypeChoices = [cardFilter]
        });

        return file?.TryGetLocalPath();
    }
}
