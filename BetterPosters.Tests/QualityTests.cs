using System;
using System.Collections.Generic;
using System.IO;
using BetterPosters.Providers;
using Jellyfin.Data.Enums;
using MediaBrowser.Model.Entities;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace BetterPosters.Tests;

public class QualityTests
{
    private static MediaStream Video(int w, int h, VideoRangeType range = VideoRangeType.SDR) => new()
    {
        Type = MediaStreamType.Video,
        Width = w,
        Height = h,
        Title = "range:" + range
    };

    // the range type is computed by Jellyfin from colour fields; the tests carry it in the title instead
    private static VideoRangeType RangeOf(MediaStream v)
        => v.Title is { } t && t.StartsWith("range:", StringComparison.Ordinal) ? Enum.Parse<VideoRangeType>(t[6..]) : VideoRangeType.SDR;

    private static QualityInfo? Q(params MediaStream[] streams) => QualityInfo.FromStreams(streams, RangeOf);

    private static MediaStream Audio(string codec, string? profile = null) => new()
    {
        Type = MediaStreamType.Audio,
        Codec = codec,
        Profile = profile
    };

    [Theory]
    [InlineData(3840, 2160, "4K")]
    [InlineData(3840, 1600, "4K")]
    [InlineData(2560, 1440, "1440p")]
    [InlineData(1920, 1080, "1080p")]
    [InlineData(1920, 800, "1080p")]
    [InlineData(1280, 720, "720p")]
    [InlineData(720, 480, "SD")]
    public void Resolution_FromFrameSize(int w, int h, string expected)
    {
        Assert.Equal(expected, Q(Video(w, h))!.Resolution);
    }

    [Fact]
    public void DolbyVision_HidesHdrWord_AndShowsVision()
    {
        var q = Q(Video(3840, 2160, VideoRangeType.DOVIWithHDR10), Audio("truehd", "TrueHD + Dolby Atmos"))!;
        Assert.True(q.DolbyVision);
        Assert.Null(q.Hdr);
        Assert.Equal("ATMOS", q.DolbyAudio);
    }

    [Theory]
    [InlineData(VideoRangeType.HDR10, "HDR")]
    [InlineData(VideoRangeType.HDR10Plus, "HDR10+")]
    [InlineData(VideoRangeType.HLG, "HLG")]
    [InlineData(VideoRangeType.SDR, null)]
    public void Hdr_Kinds(VideoRangeType range, string? expected)
    {
        Assert.Equal(expected, Q(Video(3840, 2160, range))!.Hdr);
    }

    [Theory]
    [InlineData("DTS-HD MA", "MASTER AUDIO")]
    [InlineData("DTS-HD MA + DTS:X", "X")]
    [InlineData("DTS-HD HRA", "HIGH RES")]
    [InlineData(null, "DIGITAL SURROUND")]
    public void Dts_FromStream(string? profile, string expected)
    {
        var q = Q(Video(1920, 1080), Audio("dts", profile))!;
        Assert.Equal(expected, q.DtsAudio);
        Assert.Null(q.DolbyAudio);
    }

    [Fact]
    public void Dts_BetterTrackBeatsLaterAc3()
    {
        var q = Q(Video(1920, 1080), Audio("dts", "DTS-HD MA"), Audio("ac3"))!;
        Assert.Equal("MASTER AUDIO", q.DtsAudio);
        Assert.Null(q.DolbyAudio);
    }

    [Fact]
    public void Atmos_BeatsEarlierDtsHdMa()
    {
        var q = Q(Video(1920, 1080), Audio("dts", "DTS-HD MA"), Audio("truehd", "TrueHD + Dolby Atmos"))!;
        Assert.Equal("ATMOS", q.DolbyAudio);
        Assert.Null(q.DtsAudio);
    }

    [Fact]
    public void AudioTie_FirstStreamWins()
    {
        var q = Q(Video(1920, 1080), Audio("ac3"), Audio("dts"))!;
        Assert.Equal("DIGITAL", q.DolbyAudio);
        Assert.Null(q.DtsAudio);
    }

    [Fact]
    public void Key_WithoutDts_IsUnchanged()
    {
        Assert.Equal("4K|HDR|-|ATMOS|imax", new QualityInfo("4K", "HDR", false, "ATMOS") { Imax = true }.Key);
        Assert.Equal("4K|-|dv|-|dts:X", (new QualityInfo("4K", null, true, null) { DtsAudio = "X" }).Key);
    }

    [Fact]
    public void DolbyDigital_FromEac3()
    {
        Assert.Equal("DIGITAL", Q(Video(1920, 1080), Audio("eac3"))!.DolbyAudio);
        Assert.Null(Q(Video(1920, 1080), Audio("aac"))!.DolbyAudio);
    }

    [Fact]
    public void NoVideo_IsNull()
    {
        Assert.Null(Q(Audio("aac")));
    }

    [Fact]
    public void Best_PrefersHigherResolution()
    {
        var a = new QualityInfo("1080p", "HDR", false, "ATMOS");
        var b = new QualityInfo("4K", null, false, null);
        Assert.Same(b, QualityInfo.Best(a, b));
    }

    [Fact]
    public void TagBottom_FindsTheTag()
    {
        using var plain = new Image<Rgba32>(500, 750, new Rgba32(30, 50, 80));
        using var tagged = plain.Clone();
        tagged.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < 70; y++)
            {
                var row = rows.GetRowSpan(y);
                for (var x = 60; x < 440; x++)
                {
                    row[x] = new Rgba32(220, 170, 100);
                }
            }
        });
        Assert.Equal(70, QualityBadgeRenderer.TagBottom(tagged, plain));
        Assert.Equal(0, QualityBadgeRenderer.TagBottom(plain, plain));
    }

    // Draws the badges on a sample poster (and any real posters in $BP_PREVIEW_IN), saved to $BP_PREVIEW_OUT for a look
    [Fact]
    public void Renders_OnPosters()
    {
        var outDir = Environment.GetEnvironmentVariable("BP_PREVIEW_OUT") ?? Path.Combine(Path.GetTempPath(), "bp-preview");
        Directory.CreateDirectory(outDir);
        var samples = new List<(string Name, QualityInfo Q)>
        {
            ("4k-dv-atmos", new QualityInfo("4K", null, true, "ATMOS")),
            ("4k-dv-dtsx", new QualityInfo("4K", null, true, null) { DtsAudio = "X" }),
            ("4k-hdr-dtshdma", new QualityInfo("4K", "HDR", false, null) { DtsAudio = "MASTER AUDIO" }),
            ("1080p-dts", new QualityInfo("1080p", null, false, null) { DtsAudio = "DIGITAL SURROUND" }),
            ("4k-hdr10p", new QualityInfo("4K", "HDR10+", false, null)),
            ("4k-hdr-dd", new QualityInfo("4K", "HDR", false, "DIGITAL")),
            ("1080p", new QualityInfo("1080p", null, false, null)),
            ("720p-hlg", new QualityInfo("720p", "HLG", false, null))
        };

        var posters = new List<(string Name, byte[] Bytes)>();
        var inDir = Environment.GetEnvironmentVariable("BP_PREVIEW_IN");
        if (inDir is not null && Directory.Exists(inDir))
        {
            foreach (var f in Directory.GetFiles(inDir, "*.jpg"))
            {
                posters.Add((Path.GetFileNameWithoutExtension(f), File.ReadAllBytes(f)));
            }
        }

        if (posters.Count == 0)
        {
            using var blank = new Image<Rgba32>(500, 750, new Rgba32(40, 60, 90));
            using var ms = new MemoryStream();
            blank.SaveAsJpeg(ms);
            posters.Add(("blank", ms.ToArray()));
        }

        foreach (var (pname, bytes) in posters)
        {
            // "<id>.jpg" has btttr.cc's trend tag, "<id>-plain.jpg" doesn't: the badges must go under the tag
            byte[]? plain = null;
            if (inDir is not null && File.Exists(Path.Combine(inDir, pname + "-plain.jpg")))
            {
                plain = File.ReadAllBytes(Path.Combine(inDir, pname + "-plain.jpg"));
            }

            foreach (var (qname, q) in samples)
            {
                var result = QualityBadgeRenderer.ApplyBadge(bytes, q, plain);
                Assert.NotEmpty(result);
                File.WriteAllBytes(Path.Combine(outDir, pname + "-" + qname + ".jpg"), result);
            }
        }
    }

    // Studio layout with a made-up logo on the real sample artwork ($BP_PREVIEW_IN), saved for a look
    [Fact]
    public void Studio_Composes()
    {
        var outDir = Environment.GetEnvironmentVariable("BP_PREVIEW_OUT") ?? Path.Combine(Path.GetTempPath(), "bp-preview");
        Directory.CreateDirectory(outDir);
        byte[] art;
        var inDir = Environment.GetEnvironmentVariable("BP_PREVIEW_IN");
        var sample = inDir is null ? null : Path.Combine(inDir, "tt0816692-bare.jpg");
        if (sample is not null && File.Exists(sample))
        {
            art = File.ReadAllBytes(sample);
        }
        else
        {
            using var blank = new Image<Rgba32>(500, 750, new Rgba32(40, 60, 90));
            using var ms = new MemoryStream();
            blank.SaveAsJpeg(ms);
            art = ms.ToArray();
        }

        // a fake logo: a white bar with transparent edges (trimmed and centred by the builder)
        byte[] logo;
        using (var l = new Image<Rgba32>(900, 300))
        {
            l.ProcessPixelRows(rows =>
            {
                for (var y = 80; y < 220; y++)
                {
                    var row = rows.GetRowSpan(y);
                    for (var x = 100; x < 800; x++)
                    {
                        row[x] = new Rgba32(255, 255, 255, 255);
                    }
                }
            });
            using var ms = new MemoryStream();
            l.SaveAsPng(ms);
            logo = ms.ToArray();
        }

        var config = new BetterPosters.Configuration.PluginConfiguration { EnableAgeRating = true };
        var info = new StudioInfo("Interstellar", 8.6f, 2014, "Adventure", "M", "Paramount");
        var q = new QualityInfo("4K", null, true, "ATMOS");
        var withLogo = StudioPosterBuilder.Compose(art, logo, info, q, config);
        var withText = StudioPosterBuilder.Compose(art, null, info, new QualityInfo("1080p", null, false, null), config);
        File.WriteAllBytes(Path.Combine(outDir, "studio-logo.jpg"), withLogo);
        File.WriteAllBytes(Path.Combine(outDir, "studio-text.jpg"), withText);
        // every badge style, with the 3D chip
        foreach (var style in Enum.GetValues<BetterPosters.Configuration.BadgeStyle>())
        {
            var styled = new BetterPosters.Configuration.PluginConfiguration { EnableAgeRating = true, BadgeStyle = style };
            File.WriteAllBytes(
                Path.Combine(outDir, "style-" + style.ToString().ToLowerInvariant() + "-3d.jpg"),
                StudioPosterBuilder.Compose(art, logo, info, q with { ThreeD = true }, styled));
            File.WriteAllBytes(
                Path.Combine(outDir, "style-" + style.ToString().ToLowerInvariant() + "-imax.jpg"),
                StudioPosterBuilder.Compose(art, logo, info, new QualityInfo("4K", "HDR", false, "ATMOS") { Imax = true }, styled));
            File.WriteAllBytes(
                Path.Combine(outDir, "style-" + style.ToString().ToLowerInvariant() + ".jpg"),
                StudioPosterBuilder.Compose(art, logo, info, new QualityInfo("4K", "HDR", false, "DIGITAL"), styled));
        }

        // the language row, in every style
        var withLangs = q with { Audio = ["EN", "FR", "JA", "DE"], Subtitles = ["EN", "ES"] };
        foreach (var style in Enum.GetValues<BetterPosters.Configuration.BadgeStyle>())
        {
            var styled = new BetterPosters.Configuration.PluginConfiguration { EnableAgeRating = true, BadgeStyle = style, EnableLanguageBadges = true };
            File.WriteAllBytes(
                Path.Combine(outDir, "lang-" + style.ToString().ToLowerInvariant() + ".jpg"),
                StudioPosterBuilder.Compose(art, logo, info, withLangs, styled));
        }

        var picked = new BetterPosters.Configuration.PluginConfiguration { EnableLanguageBadges = true, BadgeLanguages = "en, fr" };
        File.WriteAllBytes(Path.Combine(outDir, "lang-picked.jpg"), StudioPosterBuilder.Compose(art, logo, info, withLangs, picked));

        using var check = Image.Load<Rgba32>(withLogo);
        Assert.Equal(StudioPosterBuilder.Width, check.Width);
        Assert.Equal(StudioPosterBuilder.Height, check.Height);
    }

    [Theory]
    [InlineData("/movies/Dune (2021) {edition-IMAX}/Dune.mkv", true)]
    [InlineData("/movies/Oppenheimer.2023.IMAX.2160p.mkv", true)]
    [InlineData("/movies/Avatar (2009)/Avatar - imax.mkv", true)]
    [InlineData("/movies/Maximum Overdrive (1986)/x.mkv", false)]
    [InlineData("/movies/Climax (2018)/Climax.mkv", false)]
    [InlineData(null, false)]
    public void Imax_FromName(string? path, bool expected)
    {
        Assert.Equal(expected, PosterService.IsImax(path));
    }

    [Fact]
    public void ThreeD_KeyAndDrawn()
    {
        var q = new QualityInfo("1080p", null, false, null);
        Assert.Equal("1080p|-|-|-", q.Key);
        Assert.Equal("1080p|-|-|-|3d", (q with { ThreeD = true }).Key);
        Assert.True(new QualityInfo(null, null, false, null) { ThreeD = true }.HasAnything);
    }

    [Fact]
    public void Languages_PickedAndCounted()
    {
        Assert.Equal("EN", LanguageLine.ToTwoLetter("eng"));
        Assert.Equal("FR", LanguageLine.ToTwoLetter("fre"));
        Assert.Equal("DE", LanguageLine.ToTwoLetter("ger"));
        Assert.Equal("ZH", LanguageLine.ToTwoLetter("chi"));
        Assert.Null(LanguageLine.ToTwoLetter("und"));
        Assert.Null(LanguageLine.ToTwoLetter(null));

        var q = new QualityInfo("1080p", null, false, null) { Audio = ["EN", "FR", "JA", "DE"], Subtitles = ["EN", "ES"] };
        var off = new BetterPosters.Configuration.PluginConfiguration();
        Assert.Null(LanguageLine.For(q, off));

        var all = LanguageLine.For(q, new BetterPosters.Configuration.PluginConfiguration { EnableLanguageBadges = true })!;
        Assert.Equal(new[] { "EN", "FR", "JA" }, all.Audio);
        Assert.Equal(1, all.AudioMore);
        Assert.Equal(new[] { "EN", "ES" }, all.Subtitles);

        var picked = LanguageLine.For(q, new BetterPosters.Configuration.PluginConfiguration { EnableLanguageBadges = true, BadgeLanguages = "en, fre" })!;
        Assert.Equal(new[] { "EN", "FR" }, picked.Audio);
        Assert.Equal(2, picked.AudioMore);
        Assert.Equal(new[] { "EN" }, picked.Subtitles);
        Assert.Equal(1, picked.SubtitlesMore);
    }

    [Fact]
    public void Languages_FromStreams()
    {
        var streams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Video, Width = 1920, Height = 1080 },
            new() { Type = MediaStreamType.Audio, Language = "eng", Codec = "aac" },
            new() { Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac" },
            new() { Type = MediaStreamType.Audio, Language = "eng", Codec = "ac3" },
            new() { Type = MediaStreamType.Subtitle, Language = "spa" },
            new() { Type = MediaStreamType.Subtitle, Language = "und" }
        };
        var q = QualityInfo.FromStreams(streams, _ => VideoRangeType.SDR)!;
        Assert.Equal(new[] { "EN", "JA" }, q.Audio);
        Assert.Equal(new[] { "ES" }, q.Subtitles);
    }
}
