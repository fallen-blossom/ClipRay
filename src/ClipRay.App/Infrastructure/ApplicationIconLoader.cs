using System.Drawing;
using System.IO;
using Forms = System.Windows.Forms;

namespace ClipRay.App.Infrastructure;

public static class ApplicationIconLoader
{
    public static Icon Load(string path) => new(path);

    public static Icon LoadOrDefault(string path) => LoadOrDefault(path, Size.Empty);

    public static Icon LoadTrayOrDefault(string path) => LoadOrDefault(path, Forms.SystemInformation.SmallIconSize);

    private static Icon LoadOrDefault(string path, Size size)
    {
        try
        {
            return new Icon(path, size);
        }
        catch (FileNotFoundException)
        {
            return (Icon)SystemIcons.Application.Clone();
        }
        catch (DirectoryNotFoundException)
        {
            return (Icon)SystemIcons.Application.Clone();
        }
    }
}
