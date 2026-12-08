using System.Text.Json;
using Gallery.Core.Models;

namespace Gallery.Desktop;

/// <summary>
/// The desktop app's own settings, in a JSON file in the user's application data folder. The source folders and the
/// folder for transcodes and edits belong to the library, so they are kept in its database, as for the web server.
/// </summary>
public sealed class DesktopSettings
{
    /// <summary>The library folder: database and thumbnails. Same default as the web server, so both can open the same library.</summary>
    public string DataDir { get; set; } = "~/.gallery";
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
    /// <summary>libheif's tools, for HEIC photos. Without them, ffmpeg is used.</summary>
    public string HeifDecPath { get; set; } = "heif-dec";
    public string HeifInfoPath { get; set; } = "heif-info";
    /// <summary>LibRaw's tools, for editing RAW files.</summary>
    public string DcrawEmuPath { get; set; } = "dcraw_emu";
    public string RawIdentifyPath { get; set; } = "raw-identify";
    /// <summary>Smallest thumbnail width in the grids. Cells grow to fill each row.</summary>
    public double ThumbSize { get; set; } = 180;
    /// <summary>The zoom that photos open at in the viewer: 0 fits them to the window, otherwise a share of their own pixels (1 = 100%).</summary>
    public double ViewerZoom { get; set; }
    /// <summary>The editor's last export choices, offered again (except "use as the main file", which is chosen each time).</summary>
    public ExportPreferences Export { get; set; } = new();
    /// <summary>The slideshow's options, as last chosen.</summary>
    public SlideshowOptions Slideshow { get; set; } = new();
    /// <summary>The collage maker's options, as last chosen.</summary>
    public CollageOptions Collage { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gallery", "desktop.json");

    public static DesktopSettings Load(string path)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(path), Json) ?? new DesktopSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        return new DesktopSettings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }

    public DesktopSettings Clone()
    {
        var copy = (DesktopSettings)MemberwiseClone();
        copy.Export = Export.Clone();
        copy.Slideshow = Slideshow.Clone();
        copy.Collage = Collage.Clone();
        return copy;
    }

    public GalleryOptions ToOptions() => new()
    {
        DataDir = DataDir, FfmpegPath = FfmpegPath, FfprobePath = FfprobePath,
        HeifDecPath = HeifDecPath, HeifInfoPath = HeifInfoPath, DcrawEmuPath = DcrawEmuPath, RawIdentifyPath = RawIdentifyPath,
    };
}

/// <summary>How the slideshow runs, as in the web gallery.</summary>
public sealed class SlideshowOptions
{
    public const string Fade = "fade", Fly = "fly";
    /// <summary>The choices for how long a photo stays on screen.</summary>
    public static readonly int[] SecondsChoices = [2, 3, 4, 5, 8, 10, 15, 20, 30, 60];

    /// <summary>How long each photo stays on screen once it has come in.</summary>
    public int Seconds { get; set; } = 5;
    /// <summary>Videos play to their end; otherwise for the same time as a photo.</summary>
    public bool VideosToEnd { get; set; } = true;
    /// <summary><see cref="Fade"/>, or <see cref="Fly"/>: the next picture flies in from the side over the one before.</summary>
    public string Transition { get; set; } = Fade;
    public bool FullScreen { get; set; } = true;

    public SlideshowOptions Clone() => (SlideshowOptions)MemberwiseClone();
}

/// <summary>The collage maker's options, as in the web gallery: the width, spacing and borders, and where it was last saved.</summary>
public sealed class CollageOptions
{
    /// <summary>The picture's width in pixels; its height follows from the layout.</summary>
    public int Width { get; set; } = 3000;
    /// <summary>Space between the photos and around the edge, of <see cref="Gap"/> pixels in <see cref="Background"/>.</summary>
    public bool Spaced { get; set; } = true;
    public int Gap { get; set; } = 20;
    public string Background { get; set; } = "#ffffff";
    /// <summary>A frame of <see cref="Border"/> pixels in <see cref="BorderColour"/> around each photo.</summary>
    public bool Bordered { get; set; }
    public int Border { get; set; } = 12;
    public string BorderColour { get; set; } = "#ffffff";
    /// <summary>The folder the last collage was saved in.</summary>
    public string? Folder { get; set; }

    public CollageOptions Clone() => (CollageOptions)MemberwiseClone();
}

/// <summary>The last export options from the editor's export panel.</summary>
public sealed class ExportPreferences
{
    /// <summary>"original", a long edge in pixels ("3840", "2048", "1080"), "custom" or "percent".</summary>
    public string Size { get; set; } = "original";
    /// <summary>The long edge for "custom", or the percentage for "percent".</summary>
    public int SizeValue { get; set; } = 2048;
    public int Quality { get; set; } = 90;
    public bool FullChroma { get; set; } = true;
    public bool KeepLocation { get; set; } = true;
    public bool SaveToGallery { get; set; } = true;
    public bool SaveCopy { get; set; }
    /// <summary>Where the last copy was saved, so the save dialog starts there.</summary>
    public string? CopyFolder { get; set; }

    public ExportPreferences Clone() => (ExportPreferences)MemberwiseClone();
}

