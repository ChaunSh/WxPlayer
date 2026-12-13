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
        public string? Url;
        public int DecodeWidth;
        public int Attempts;
        public bool Hooked;
    }

    public static void Load(Image image, string? url, int decodeWidth = 0)
    {
        var state = States.GetOrCreateValue(image);
        state.Generation++;
        state.Url = url;
        state.DecodeWidth = decodeWidth;
        state.Attempts = 0;

        if (!state.Hooked)
        {
            state.Hooked = true;
            image.ImageFailed += OnImageFailed;
            image.Unloaded += OnImageUnloaded;
        }

        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            image.Source = null;
            return;
        }

        Assign(image, uri, decodeWidth, bypassCache: false);
    }

    private static void Assign(Image image, Uri uri, int decodeWidth, bool bypassCache)
    {
        var bmp = new BitmapImage
        {
            CreateOptions = bypassCache ? BitmapCreateOptions.IgnoreImageCache : BitmapCreateOptions.None
        };
        if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
        bmp.UriSource = uri;
        image.Source = bmp;
    }

    private static void OnImageUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image image && States.TryGetValue(image, out var state))
            state.Generation++;
    }

    private static void OnImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is not Image image || !States.TryGetValue(image, out var state)) return;
        if (state.Attempts >= RetryDelaysMs.Length) return;
        if (string.IsNullOrWhiteSpace(state.Url) || !Uri.TryCreate(state.Url, UriKind.Absolute, out var uri)) return;
        // Only retry remote HTTP(S) resources
        if (uri.Scheme is not ("http" or "https")) return;

        int delay = RetryDelaysMs[state.Attempts++];
        int gen = state.Generation;
        int decodeWidth = state.DecodeWidth;
        _ = RetryAsync(image, state, gen, uri, decodeWidth, delay);
    }

    private static async Task RetryAsync(Image image, State state, int gen, Uri uri, int decodeWidth, int delayMs)
    {
        try { await Task.Delay(delayMs); }
        catch { return; }
        if (state.Generation != gen || !image.IsLoaded) return;
        image.DispatcherQueue?.TryEnqueue(() =>
        {
            if (state.Generation != gen || !image.IsLoaded) return;
            Assign(image, uri, decodeWidth, bypassCache: true);
        });
    }
}
