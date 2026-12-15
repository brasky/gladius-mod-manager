using System.Buffers.Binary;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Gladius.Manager;

internal sealed partial class ManagerWindow
{
    private readonly SemaphoreSlim images = new(4);
    private readonly Dictionary<string, byte[]> previews = [];

    private Control Artwork(ModCard item)
    {
        var fallback = new CoverArt(item.Id, item.Kind);
        if (item.Remote != null ? !item.Remote.Files.ContainsKey("thumbnail.png") : item.Local?.HasThumbnail != true)
            return fallback;
        var image = new Image { Stretch = Stretch.UniformToFill };
        var panel = new Grid { ClipToBounds = true, Children = { fallback, image } };
        CancellationTokenSource? loading = null;
        image.DetachedFromVisualTree += (_, _) =>
        {
            loading?.Cancel();
            if (image.Source is Bitmap bitmap) bitmap.Dispose();
            image.Source = null;
        };
        image.AttachedToVisualTree += async (_, _) =>
        {
            using var request = new CancellationTokenSource();
            loading = request;
            try
            {
                var token = request.Token;
                await images.WaitAsync(token);
                try
                {
                    byte[] bytes;
                    if (item.Remote is { } remote)
                    {
                        if (!previews.TryGetValue(remote.Key, out bytes!))
                        {
                            bytes = await registry.ThumbnailAsync(remote, token);
                            if (previews.Count >= 24) previews.Remove(previews.Keys.First());
                            previews[remote.Key] = bytes;
                        }
                    }
                    else
                    {
                        var file = Path.Combine(item.Key, "thumbnail.png");
                        bytes = await File.ReadAllBytesAsync(file, token);
                    }
                    token.ThrowIfCancellationRequested();
                    if (bytes.Length < 24 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 })
                        || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is 0 or > 2048
                        || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is 0 or > 2048) return;
                    using var data = new MemoryStream(bytes);
                    image.Source = new Bitmap(data);
                    fallback.IsVisible = false;
                }
                finally { images.Release(); }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException
                or UnauthorizedAccessException or OperationCanceledException or ArgumentException or InvalidOperationException)
            {
                // A missing preview never blocks browsing or installing.
            }
            finally { if (loading == request) loading = null; }
        };
        return panel;
    }
}
