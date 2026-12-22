using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PodBridge.App;

/// <summary>One colour of one HomePod model and the name of its picture on Apple's image server.</summary>
public sealed record Finish(string Key, string Label, string Asset);

/// <summary>
/// Product pictures are fetched from Apple's image server the first time they are needed and cached
/// next to the settings; they are not shipped with the app.
/// </summary>
public static class HomePodImages
{
    private const string Server = "https://store.storeimages.cdn-apple.com/1/as-images.apple.com/is/";

    private static readonly Finish[] Mini =
    {
        new("midnight", "Midnight", "homepod-mini-select-midnight-202407"),
        new("spacegray", "Space Gray", "homepod-mini-select-spacegray-202010"),
        new("white", "White", "homepod-mini-select-white-202010"),
        new("blue", "Blue", "homepod-mini-select-blue-202110"),
        new("yellow", "Yellow", "homepod-mini-select-yellow-202110"),
        new("orange", "Orange", "homepod-mini-select-orange-202110"),
    };

    private static readonly Finish[] Large =
    {
        new("midnight", "Midnight", "homepod-select-midnight-202210"),
        new("white", "White", "homepod-select-white-202210"),
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly Dictionary<string, Task<ImageSource?>> Loaded = new();

    public static bool IsMini(string model) => model.StartsWith("AudioAccessory5", StringComparison.Ordinal);

    public static IReadOnlyList<Finish> For(string model) => IsMini(model) ? Mini : Large;

    /// <summary>
    /// Pick a finish from the enclosure colour code the HomePod advertises. Known codes: 33 on a dark
    /// HomePod mini, 1 on a Midnight HomePod, 2 is Apple's usual code for white. Anything else falls
    /// back to the dark finish and can be corrected by right-clicking the picture.
    /// </summary>
    public static Finish Detect(string model, int colorCode, string? chosen)
    {
        var finishes = For(model);
        var manual = finishes.FirstOrDefault(f => f.Key == chosen);
        if (manual != null) return manual;

        string key = colorCode switch
        {
            2 => "white",
            1 when IsMini(model) => "spacegray",
            _ => "midnight",
        };
        return finishes.FirstOrDefault(f => f.Key == key) ?? finishes[0];
    }

    /// <summary>Null when the picture is not cached and Apple's server cannot be reached. UI thread only.</summary>
    public static async Task<ImageSource?> LoadAsync(Finish finish)
    {
        if (!Loaded.TryGetValue(finish.Asset, out var task)) Loaded[finish.Asset] = task = Fetch(finish.Asset);
        var image = await task;
        if (image == null) Loaded.Remove(finish.Asset);   // try again later
        return image;
    }

    private static Task<ImageSource?> Fetch(string asset) => Task.Run(async () =>
    {
        var path = Path.Combine(AppSettings.Folder, "images", asset + ".png");
        try
        {
            if (!File.Exists(path))
            {
                var data = await Http.GetByteArrayAsync($"{Server}{asset}?wid=400&hei=400&fmt=png-alpha");
                if (data.Length is < 100 or > 5_000_000 || data[0] != 0x89 || data[1] != 'P') return null;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path + ".tmp", data);
                File.Move(path + ".tmp", path, overwrite: true);
            }
            return (ImageSource?)Trimmed(path);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException
                                      or UnauthorizedAccessException or NotSupportedException or FileFormatException)
        {
            return null;
        }
    });

    /// <summary>Apple frames each colour differently, so crop to the speaker itself.</summary>
    private static BitmapSource Trimmed(string path)
    {
        using var stream = File.OpenRead(path);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);

        int left = width, top = height, right = -1, bottom = -1;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            if (pixels[(y * width + x) * 4 + 3] < 40) continue;     // ignore faint shadow
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }

        BitmapSource result = right < left
            ? bitmap
            : new CroppedBitmap(bitmap, new Int32Rect(left, top, right - left + 1, bottom - top + 1));
        result.Freeze();
        return result;
    }
}
