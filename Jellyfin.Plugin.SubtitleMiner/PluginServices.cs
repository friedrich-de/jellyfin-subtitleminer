using System;
using Jellyfin.Plugin.SubtitleMiner.Anki;
using Jellyfin.Plugin.SubtitleMiner.Api;
using Jellyfin.Plugin.SubtitleMiner.Dictionary;
using Jellyfin.Plugin.SubtitleMiner.Library;
using Jellyfin.Plugin.SubtitleMiner.Media;
using Jellyfin.Plugin.SubtitleMiner.Playback;
using Jellyfin.Plugin.SubtitleMiner.Settings;
using Jellyfin.Plugin.SubtitleMiner.Subtitles;

namespace Jellyfin.Plugin.SubtitleMiner;

/// <summary>
/// The plugin's own services in one object, so the controllers Jellyfin creates can ask for them.
/// </summary>
public sealed class PluginServices
{
    internal PluginServices(
        PageFiles page,
        ICallerResolver callers,
        ServerInfo server,
        PlaybackTracker tracker,
        IMediaLibrary library,
        SubtitleStore subtitles,
        MediaCutter cutter,
        UserSettingsStore settings,
        ISharedSettings shared,
        AnkiClient ankiClient,
        AnkiGate anki,
        DictionaryServices dictionaries,
        TimeProvider time)
    {
        Page = page;
        Callers = callers;
        Server = server;
        Tracker = tracker;
        Library = library;
        Subtitles = subtitles;
        Cutter = cutter;
        Settings = settings;
        Shared = shared;
        AnkiClient = ankiClient;
        Anki = anki;
        Dictionaries = dictionaries.Library;
        DictionaryDownloads = dictionaries.Downloads;
        DictionaryScratch = dictionaries.Scratch;
        DictionaryUpdates = dictionaries.Updates;
        WordAudio = dictionaries.WordAudio;
        Time = time;
    }

    internal PageFiles Page { get; }

    internal ICallerResolver Callers { get; }

    internal ServerInfo Server { get; }

    internal PlaybackTracker Tracker { get; }

    internal IMediaLibrary Library { get; }

    internal SubtitleStore Subtitles { get; }

    internal MediaCutter Cutter { get; }

    internal UserSettingsStore Settings { get; }

    internal ISharedSettings Shared { get; }

    internal AnkiClient AnkiClient { get; }

    internal AnkiGate Anki { get; }

    internal DictionaryLibrary Dictionaries { get; }

    internal DictionaryDownloader DictionaryDownloads { get; }

    /// <summary>Gets the folder where uploaded and downloaded dictionaries wait for their import.</summary>
    internal string DictionaryScratch { get; }

    /// <summary>Gets what keeps the dictionaries up to date.</summary>
    internal DictionaryUpdates DictionaryUpdates { get; }

    /// <summary>Gets where the sound of a word comes from.</summary>
    internal WordAudioSource WordAudio { get; }

    internal TimeProvider Time { get; }
}

/// <summary>
/// The dictionaries, what downloads them and keeps them up to date, where their zips wait for their import, and where
/// words' sounds come from.
/// </summary>
/// <param name="Library">The dictionaries.</param>
/// <param name="Downloads">What downloads them.</param>
/// <param name="Scratch">Where zips wait.</param>
/// <param name="Updates">What keeps them up to date.</param>
/// <param name="WordAudio">Where words' sounds come from.</param>
internal sealed record DictionaryServices(DictionaryLibrary Library, DictionaryDownloader Downloads, string Scratch, DictionaryUpdates Updates, WordAudioSource WordAudio);
