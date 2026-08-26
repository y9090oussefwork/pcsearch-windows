namespace PCSearch.Core.Services;

public interface IFileLauncher
{
    void Open(string path);
    void OpenContainingFolder(string path);
}
