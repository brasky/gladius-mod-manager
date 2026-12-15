using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Gladius.Formats.Bec;
using Gladius.Formats.Containers;
using Gladius.Formats.Textures;

namespace Gladius.Manager;

internal sealed partial class ManagerWindow
{
    // The header shows the title screen's own "GLADIUS", cut from the player's game files at startup so
    // the repository never carries the artwork. Until then, or if the files can't be read, it stays text.
    private void LoadWordmark()
    {
        string? path = package.Text;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        _ = Task.Run(() =>
        {
            try
            {
                using var game = GodPackage.Open(path);
                var fs = new Xdvdfs(game);
                if (fs.Find("gladius.bec") is not { } bec) return;
                using var stream = fs.OpenFile(bec);
                using var archive = BecArchive.Open(stream, ownsStream: false);
                if (TitleWordmark.Extract(archive) is not { } art) return;
                Dispatcher.UIThread.Post(() => ShowWordmark(art.Width, art.Height, art.Rgba));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { }
        });
    }

    private void ShowWordmark(int width, int height, byte[] rgba)
    {
        var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using (var buffer = bitmap.Lock())
            for (int y = 0; y < height; y++)
                System.Runtime.InteropServices.Marshal.Copy(rgba, y * width * 4, buffer.Address + y * buffer.RowBytes, width * 4);
        var image = new Image { Source = bitmap, Height = 34, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 6, 0) };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        brandSlot.Content = image;
    }
}
