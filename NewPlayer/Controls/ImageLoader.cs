using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace NewPlayer.Controls;

/// <summary>
/// Loads remote or local images into XAML Image controls with automatic exponential-backoff
/// reload on transient network failure, safe for recycled ListView containers.
/// </summary>
internal static class ImageLoader
{
    private static readonly int[] RetryDelaysMs = [1500, 3500, 7000];
    private static readonly ConditionalWeakTable<Image, State> States = [];

    private sealed class State
    {
        public int Generation;
        public Uri? SourceUri;
        public int DecodeWidth;
        public int Attempts;
        public bool Hooked;
    }

    public static void Load(Image image, string? url, int decodeWidth = 0)
    {
        var state = States.GetOrCreateValue(image);
        Uri.TryCreate(url, UriKind.Absolute, out var uri);
        if (uri is not null && state.SourceUri == uri && state.DecodeWidth == decodeWidth &&
            image.Source is BitmapImage current && current.UriSource == uri && state.Attempts == 0)
            return;
        state.Generation++;
        state.SourceUri = uri;
        state.DecodeWidth = decodeWidth;
        state.Attempts = 0;

        if (!state.Hooked)
        {
            state.Hooked = true;
            image.ImageFailed += OnImageFailed;
            image.Loaded += OnImageLoaded;
            image.Unloaded += OnImageUnloaded;
        }

        if (uri is null || !image.IsLoaded)
        {
            image.Source = null;
            return;
        }

        Assign(image, uri, decodeWidth, bypassCache: false);
    }

    private static void OnImageLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image { Source: null } image && States.TryGetValue(image, out var state) &&
            state.SourceUri is { } uri)
            Assign(image, uri, state.DecodeWidth, bypassCache: false);
    }

    private static void Assign(Image image, Uri uri, int decodeWidth, bool bypassCache)
    {
        var bmp = new BitmapImage
        {
            CreateOptions = bypassCache ? BitmapCreateOptions.IgnoreImageCache : BitmapCreateOptions.None
        };
        if (decodeWidth > 0)
        {
            bmp.DecodePixelType = DecodePixelType.Logical;
            bmp.DecodePixelWidth = decodeWidth;
        }
        bmp.UriSource = uri;
        image.Source = bmp;
    }

    private static void OnImageUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image image && States.TryGetValue(image, out var state))
        {
            state.Generation++;
            state.Attempts = 0;
            image.Source = null;
        }
    }

    private static void OnImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is not Image image || !States.TryGetValue(image, out var state)) return;
        if (!image.IsLoaded || state.Attempts >= RetryDelaysMs.Length) return;
        if (state.SourceUri is not { } uri || (image.Source as BitmapImage)?.UriSource != uri) return;
        // Only retry remote HTTP(S) resources
        if (uri.Scheme is not ("http" or "https")) return;

        int delay = RetryDelaysMs[state.Attempts++];
        int gen = state.Generation;
        int decodeWidth = state.DecodeWidth;
        _ = RetryAsync(new WeakReference<Image>(image), state, gen, uri, decodeWidth, delay);
    }

    private static async Task RetryAsync(WeakReference<Image> target, State state, int gen, Uri uri, int decodeWidth, int delayMs)
    {
        await Task.Delay(delayMs);
        if (state.Generation != gen || !target.TryGetTarget(out var image)) return;
        image.DispatcherQueue?.TryEnqueue(() =>
        {
            if (state.Generation != gen || !image.IsLoaded) return;
            Assign(image, uri, decodeWidth, bypassCache: true);
        });
    }
}
