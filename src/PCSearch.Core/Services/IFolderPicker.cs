namespace PCSearch.Core.Services;

public interface IFolderPicker
{
    string? PickFolder(string? initialDirectory = null);
}
