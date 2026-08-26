using System.Diagnostics;
using System.IO;
using PCSearch.Core.Services;

namespace PCSearch.Windows;

public sealed class WindowsFileLauncher : IFileLauncher
{
    public void Open(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            throw new FileNotFoundException("The indexed item no longer exists.", path);
        }

        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    public void OpenContainingFolder(string path)
    {
        if (Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return;
        }

        string? directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
        {
            throw new DirectoryNotFoundException(path);
        }

        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        else
        {
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
    }
}
