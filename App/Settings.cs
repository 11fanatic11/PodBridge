using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using PodBridge.Core.Audio;

namespace PodBridge.App;

public sealed class SpeakerPref
{
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public bool Enabled { get; set; }

    /// <summary>This speaker's volume, 0-100.</summary>
    public int? Level { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public SoundMode Sound { get; set; } = SoundMode.All;

    /// <summary>Colour picked by right-clicking the picture; null means detect it.</summary>
    public string? Finish { get; set; }

    /// <summary>Written by version 1.0 as a baseline scaled by the master. Read once, then dropped.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Volume { get; set; }
}

public sealed class AppSettings
{
    public int MasterVolume { get; set; } = 50;
    public string? CaptureDevice { get; set; }

    /// <summary>Extra level in dB for an input source such as a line-in jack.</summary>
    public int InputBoost { get; set; }
    public bool StartMinimized { get; set; }
    public bool StartWithWindows { get; set; }
    public bool LightTheme { get; set; }
    public Dictionary<string, SpeakerPref> Speakers { get; set; } = new();

    /// <summary>PODBRIDGE_HOME points a second, throwaway copy of the app somewhere else for testing.</summary>
    public static string? HomeOverride => Environment.GetEnvironmentVariable("PODBRIDGE_HOME");

    public static string Folder => HomeOverride
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PodBridge");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
