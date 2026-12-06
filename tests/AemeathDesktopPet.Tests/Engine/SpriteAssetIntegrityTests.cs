using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AemeathDesktopPet.Engine;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Tests.Engine;

public class SpriteAssetIntegrityTests
{
    private static readonly string[] ExpectedNewGifs =
    {
        "stretch_yawn.gif",
        "read_book.gif",
        "type_laptop.gif",
        "sip_drink.gif",
        "idol_dance.gif",
        "hologram_hack.gif",
        "wave_goodbye.gif",
        "celebrate.gif",
        "pomodoro_focus.gif",
        "pomodoro_break.gif",
        "weather_react.gif",
        "shy_blush.gif",
        "sleepy_nod.gif",
        "sit_window_bar.gif",
        "react_notification.gif",
        "peek_bottom.gif",
        "play_game.gif",
        "sleep_curl.gif",
        "lie_on_window.gif",
    };

    private static string ResolveSpritesRoot()
    {
        var outputDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "Sprites");
        if (Directory.Exists(Path.Combine(outputDir, "Aemeath")))
            return outputDir;

        var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "AemeathDesktopPet", "Resources", "Sprites");
            if (Directory.Exists(Path.Combine(candidate, "Aemeath")))
                return candidate;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate Resources/Sprites directory.");
    }

    private static string ResolveSpritePath(string spritesRoot, string gifKey)
    {
        var fileName = gifKey.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
            ? gifKey
            : $"{gifKey}.gif";

        foreach (var sub in new[] { "Aemeath", "Seal", "Effects" })
        {
            var path = Path.Combine(spritesRoot, sub, fileName);
            if (File.Exists(path))
                return path;
        }

        return Path.Combine(spritesRoot, "Aemeath", fileName);
    }

    [Fact]
    public void All41PetStates_ReferencedGifs_ExistDecodeAndConvertToPbgra32()
    {
        var spritesRoot = ResolveSpritesRoot();
        var checkedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var state in Enum.GetValues<PetState>())
        {
            var anim = BehaviorEngine.GetAnimation(state);
            Assert.False(string.IsNullOrWhiteSpace(anim.GifFileName), $"Missing GIF mapping for {state}");
            Assert.True(anim.Fps > 0, $"Invalid FPS for {state}");

            var path = ResolveSpritePath(spritesRoot, anim.GifFileName);
            Assert.True(File.Exists(path), $"Sprite file not found for {state}: {path}");

            if (!checkedFiles.Add(path))
                continue;

            using var stream = File.OpenRead(path);
            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Assert.True(decoder.Frames.Count >= 1, $"No frames decoded from {path}");

            foreach (var frame in decoder.Frames)
            {
                var converted = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
                converted.Freeze();
                Assert.True(converted.PixelWidth > 0);
                Assert.True(converted.PixelHeight > 0);
            }
        }
    }

    [Fact]
    public void All19NewGifs_ExistAre200x200_HaveMultipleFramesAndConvertToPbgra32()
    {
        var spritesRoot = ResolveSpritesRoot();
        var aemeathDir = Path.Combine(spritesRoot, "Aemeath");

        foreach (var gifName in ExpectedNewGifs)
        {
            var path = Path.Combine(aemeathDir, gifName);
            Assert.True(File.Exists(path), $"Missing new GIF asset: {path}");

            using var stream = File.OpenRead(path);
            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Assert.True(decoder.Frames.Count >= 4, $"{gifName} expected >= 4 frames, got {decoder.Frames.Count}");

            foreach (var frame in decoder.Frames)
            {
                Assert.Equal(200, frame.PixelWidth);
                Assert.Equal(200, frame.PixelHeight);

                var converted = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
                converted.Freeze();
                Assert.Equal(200, converted.PixelWidth);
                Assert.Equal(200, converted.PixelHeight);
            }
        }
    }

    [Fact]
    public void BonusAssets_LaughFlyingAndSeal_ExistDecodeAndPreloadInAnimationEngine()
    {
        var spritesRoot = ResolveSpritesRoot();

        foreach (var (folder, fileName) in new[] { ("Aemeath", "laugh_flying.gif"), ("Seal", "seal.gif") })
        {
            var path = Path.Combine(spritesRoot, folder, fileName);
            Assert.True(File.Exists(path), $"Missing bonus sprite asset: {path}");

            using var stream = File.OpenRead(path);
            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Assert.True(decoder.Frames.Count >= 1);

            var converted = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Pbgra32, null, 0);
            converted.Freeze();
            Assert.True(converted.PixelWidth > 0 && converted.PixelHeight > 0);
        }

        var animEngine = new AnimationEngine(spritesRoot);
        animEngine.PreloadAll();

        Assert.True(animEngine.HasAnimation("laugh_flying"));
        Assert.True(animEngine.HasAnimation("seal"));

        foreach (var gifName in ExpectedNewGifs)
        {
            var key = Path.GetFileNameWithoutExtension(gifName);
            Assert.True(animEngine.HasAnimation(key), $"AnimationEngine.PreloadAll did not index '{key}'");
        }
    }

    [Theory]
    [InlineData(PetState.StretchYawn)]
    [InlineData(PetState.WaveGoodbye)]
    [InlineData(PetState.Celebrate)]
    [InlineData(PetState.ShyBlush)]
    [InlineData(PetState.ReactNotification)]
    public void NewOneShotStates_FireAnimationCompletedCleanly(PetState oneShotState)
    {
        var spritesRoot = ResolveSpritesRoot();
        var animEngine = new AnimationEngine(spritesRoot);
        animEngine.PreloadAll();

        var anim = BehaviorEngine.GetAnimation(oneShotState);
        Assert.False(anim.Loop);

        var frames = animEngine.GetFrames(anim.GifFileName);
        Assert.NotNull(frames);
        Assert.True(frames!.Length >= 1);

        bool completed = false;
        animEngine.AnimationCompleted += () => completed = true;
        animEngine.Play(anim);

        for (int i = 0; i < frames.Length; i++)
            animEngine.SimulateTick();

        Assert.True(completed, $"Expected AnimationCompleted to fire for one-shot state {oneShotState}");
        Assert.False(animEngine.IsPlaying);
    }
}
