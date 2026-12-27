using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleMiner.Dictionary;

/// <summary>A dictionary that could not be asked for a newer revision.</summary>
/// <param name="Title">The dictionary's title.</param>
/// <param name="Error">Why.</param>
internal sealed record UpdateProblem(string Title, string Error);

/// <summary>
/// Keeps the dictionaries up to date the way Yomitan does: a dictionary that can be updated names an address that
/// tells its newest revision, and when that is newer than the one here, it is downloaded and takes the old one's
/// place. The server looks by itself once a day, unless an administrator turned that off, and whenever one asks.
/// </summary>
internal sealed partial class DictionaryUpdates : BackgroundService
{
    /// <summary>The server looks by itself when the last look is this long ago.</summary>
    internal static readonly TimeSpan Between = TimeSpan.FromDays(1);

    /// <summary>How long after its start the server first thinks of looking, so as not to slow the start.</summary>
    internal static readonly TimeSpan StartAfter = TimeSpan.FromMinutes(2);

    /// <summary>How often the server thinks of looking.</summary>
    internal static readonly TimeSpan ThinkEvery = TimeSpan.FromMinutes(30);

    /// <summary>So often the server fetches by itself a revision that is announced but not there.</summary>
    internal const int TriesForOneNotThere = 3;

    private readonly DictionaryLibrary _library;
    private readonly DictionaryDownloader _downloads;
    private readonly string _scratch;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private CancellationTokenSource? _looking;
    private Task _look = Task.CompletedTask;
    private IReadOnlyList<UpdateProblem> _problems = [];

    /// <summary>
    /// Revisions that were announced for a dictionary while its download still gave an older one, and how often: a
    /// download can come a little after its announcement, but one that never does is not fetched every day.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string Revision, int Times)> _notYetThere = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="DictionaryUpdates"/> class.</summary>
    /// <param name="library">The dictionaries.</param>
    /// <param name="downloads">What downloads them.</param>
    /// <param name="scratch">Where their zips wait for their import.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public DictionaryUpdates(DictionaryLibrary library, DictionaryDownloader downloads, string scratch, TimeProvider time, ILogger logger)
    {
        _library = library;
        _downloads = downloads;
        _scratch = scratch;
        _time = time;
        _logger = logger;
    }

    /// <summary>Gets a value indicating whether the server looks for newer revisions now.</summary>
    public bool Looking
    {
        get
        {
            lock (_gate)
            {
                return _looking is not null;
            }
        }
    }

    /// <summary>Gets the dictionaries that could not be asked at the last look.</summary>
    public IReadOnlyList<UpdateProblem> Problems
    {
        get
        {
            lock (_gate)
            {
                return _problems;
            }
        }
    }

    /// <summary>Gets the look that runs or ran last, for tests that wait for it.</summary>
    internal Task Look
    {
        get
        {
            lock (_gate)
            {
                return _look;
            }
        }
    }

    /// <summary>Whether a dictionary names where its newest revision is told and where it is downloaded.</summary>
    /// <param name="info">The dictionary.</param>
    /// <returns>Whether it can be updated.</returns>
    public static bool Updatable(DictionaryInfo info) => info.IndexUrl is { Length: > 0 } && info.DownloadUrl is { Length: > 0 };

    /// <summary>
    /// Whether <paramref name="latest"/> is a newer revision than <paramref name="current"/>, as Yomitan compares
    /// them: numbers with dots between part by part when both have as many, anything else as text.
    /// </summary>
    /// <param name="current">The revision here.</param>
    /// <param name="latest">The revision announced.</param>
    /// <returns>Whether it is newer.</returns>
    public static bool IsNewer(string current, string latest)
    {
        if (Numbers().IsMatch(current) && Numbers().IsMatch(latest))
        {
            var here = current.Split('.');
            var there = latest.Split('.');
            if (here.Length == there.Length)
            {
                for (var i = 0; i < here.Length; i++)
                {
                    var (a, b) = (here[i].TrimStart('0'), there[i].TrimStart('0'));
                    var order = a.Length != b.Length ? a.Length - b.Length : string.CompareOrdinal(a, b);
                    if (order != 0)
                    {
                        return order < 0;
                    }
                }

                return false;
            }
        }

        return string.CompareOrdinal(current, latest) < 0;
    }

    /// <summary>
    /// Looks for newer revisions and imports those there are, beside the caller. Nothing happens when a look runs
    /// already.
    /// </summary>
    public void Start() => _ = Begin(asked: true);

    /// <summary>Stops a look that runs. The imports it began are the library's to stop.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _looking?.Cancel();
        }
    }

    /// <summary>Looks by itself when that is due and wanted.</summary>
    /// <returns>The look, or a finished task when there is none to do.</returns>
    internal Task LookWhenDue()
    {
        // A clock that was set back does not put the next look off for ever.
        var now = _time.GetUtcNow();
        var due = _library.UpdatesChecked is not { } last || now - last >= Between || last > now;
        return due && _library.AutomaticUpdates && _library.Installed.Any(item => Updatable(item.Reader.Info))
            ? Begin(asked: false)
            : Task.CompletedTask;
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _stopping.Cancel();
        base.Dispose();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartAfter, _time, stoppingToken).ConfigureAwait(false);
            while (true)
            {
                // Whatever a look comes to, the server goes on.
                await LookWhenDue().WaitAsync(stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await Task.Delay(ThinkEvery, _time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            Cancel();
        }
    }

    private Task Begin(bool asked)
    {
        lock (_gate)
        {
            if (_looking is null && !_stopping.IsCancellationRequested)
            {
                _looking = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                _problems = [];
                var token = _looking.Token;
                _look = Task.Run(() => LookAsync(asked, token), CancellationToken.None);
            }

            return _look;
        }
    }

    private async Task LookAsync(bool asked, CancellationToken token)
    {
        var problems = new List<UpdateProblem>();
        try
        {
            foreach (var info in _library.Installed.Select(item => item.Reader.Info).Where(Updatable).ToList())
            {
                try
                {
                    await LookAtAsync(info, asked, token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is DictionaryFetchException or InvalidDataException)
                {
                    _logger.LogWarning("Could not look for a newer revision of the dictionary {Title}: {Reason}", info.Title, error.Message);
                    problems.Add(new UpdateProblem(info.Title, error.Message));
                }
            }

            _library.UpdatesChecked = _time.GetUtcNow();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The next look is as due as it was.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Whatever went wrong, the look ends, so that the next one may start.
            _logger.LogWarning(error, "Could not look for newer revisions of the dictionaries");
        }
        finally
        {
            lock (_gate)
            {
                _looking?.Dispose();
                _looking = null;
                _problems = problems;
            }
        }
    }

    /// <summary>Asks for a dictionary's newest revision, and has it imported when it is newer than the one here.</summary>
    private async Task LookAtAsync(DictionaryInfo info, bool asked, CancellationToken token)
    {
        if (!DictionaryDownloader.TryRead(info.IndexUrl, out var index))
        {
            throw new DictionaryFetchException("The dictionary names no web address for its updates.");
        }

        var latest = YomitanArchive.ReadIndex(await _downloads.ReadAsync(index!, YomitanArchive.MaxSmallFileBytes, token).ConfigureAwait(false));
        if (latest.Revision.Length == 0)
        {
            throw new DictionaryFetchException("The address for its updates tells no revision.");
        }

        if (!IsNewer(info.Revision, latest.Revision))
        {
            return;
        }

        var missing = _notYetThere.GetValueOrDefault(info.Id);
        if (missing.Revision != latest.Revision)
        {
            missing = (latest.Revision, 0);
        }

        if (!asked && missing.Times >= TriesForOneNotThere)
        {
            return;
        }

        if (!DictionaryDownloader.TryRead(latest.DownloadUrl ?? info.DownloadUrl, out var address))
        {
            throw new DictionaryFetchException("The dictionary names no web address for its newer revision.");
        }

        token.ThrowIfCancellationRequested();
        _logger.LogInformation("The dictionary {Title} has a newer revision, {Revision}", info.Title, latest.Revision);
        var taken = _library.TryStartImport(
            address!.OriginalString,
            async (progress, stop) =>
            {
                var zip = await _downloads.DownloadAsync(address, _scratch, progress, stop).ConfigureAwait(false);
                try
                {
                    var revision = YomitanArchive.ReadIndex(zip).Revision;
                    if (IsNewer(info.Revision, revision))
                    {
                        return zip;
                    }

                    _notYetThere[info.Id] = missing with { Times = missing.Times + 1 };
                    throw new DictionaryFetchException($"Revision {latest.Revision} of {info.Title} is announced, but its download still gives revision {revision}.");
                }
                catch
                {
                    File.Delete(zip);
                    throw;
                }
            },
            updates: info.Id);
        if (!taken)
        {
            throw new DictionaryFetchException($"Revision {latest.Revision} is there, but too many imports are waiting. Look again when they are done.");
        }
    }

    [GeneratedRegex(@"^([0-9]+\.)*[0-9]+$")]
    private static partial Regex Numbers();
}
