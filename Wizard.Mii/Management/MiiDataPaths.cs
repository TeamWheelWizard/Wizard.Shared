using System.IO.Abstractions;

namespace WheelWizard.WiiManagement;

public static class MiiDataPaths
{
    public static string GetMiiDbFilePath(this IPath path, string nandFolder) =>
        path.Combine(nandFolder, "shared2", "menu", "FaceLib", "RFL_DB.dat");
}
