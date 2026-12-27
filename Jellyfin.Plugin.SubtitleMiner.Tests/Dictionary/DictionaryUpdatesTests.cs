using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubtitleMiner.Api;
using Jellyfin.Plugin.SubtitleMiner.Dictionary;
using Jellyfin.Plugin.SubtitleMiner.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.SubtitleMiner.Tests.Dictionary;

/// <summary>Dictionaries that name where their newer revisions are, kept up to date.</summary>
public sealed class DictionaryUpdatesTests : IDisposable
{
    private readonly TestServices _test = new();

    public DictionaryUpdatesTests() => _test.SignInAs(administrator: true);

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData("2026.12.26", "2026.12.27", true)]
    [InlineData("2026.12.26", "2026.12.26", false)]
    [InlineData("2026.12.26", "2026.12.25", false)]
    [InlineData("2026.9.30", "2026.10.1", true)]
    [InlineData("2026.10.1", "2026.9.30", false)]
    [InlineData("2026.09.01", "2026.9.1", false)]
    [InlineData("9", "10", true)]
    [InlineData("99999999999999999999", "100000000000000000000", true)]
    [InlineData("2026.11.23.0", "2026.12.23.0", true)]
    [InlineData("1.2", "1.2.1", true)]
    [InlineData("1.10.1", "1.9", true)]
    [InlineData("JMnedict.2026-12-26", "JMnedict.2026-12-27", true)]
    [InlineData("JMnedict.2026-12-27", "JMnedict.2026-12-27", false)]
    [InlineData("jpdb_9", "jpdb_10", false)]
    [InlineData("", "1", true)]
    public void A_revision_is_newer_as_yomitan_has_it(string current, string latest, bool newer) =>
        Assert.Equal(newer, DictionaryUpdates.IsNewer(current, latest));

    [Fact]
    public async Task A_newer_revision_takes_the_place_of_the_old_one_whatever_its_title()
    {
        await Import(new YomitanZip { Title = "Other", Terms = { YomitanZip.Term("猫", "ねこ", string.Empty, "cat") } });
        await Import(Words("1", title: "Words [1]"));
        var ids = _test.Dictionaries.Installed.Select(item => item.Reader.Info.Id).ToList();
        Assert.True(_test.Dictionaries.Arrange([ids[1], ids[0]], [ids[1]]));
        Publish(Words("2", "newer", "Words [2]"));

        var view = await Look();

        Assert.Equal([("Words [2]", "2", false), ("Other", "1", true)], view.Dictionaries.Select(item => (item.Title, item.Revision, item.Enabled)));
        Assert.Equal([true, false], view.Dictionaries.Select(item => item.Updatable));
        Assert.Equal(("done", "Words [2]"), (view.Import.State, view.Import.Title));
        Assert.Equal((true, false, _test.Time.Now), (view.Updates.Automatic, view.Updates.Looking, view.Updates.Looked!.Value));
        Assert.Empty(view.Updates.Problems);
        Assert.Equal([Index, Download], _test.DownloadNetwork.Asked.Select(uri => uri.AbsoluteUri));
        Assert.Empty(Directory.GetFiles(Path.Combine(_test.Scratch, "dictionary-uploads")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_test.Scratch, "dictionaries"), "*.db").Length);

        // The next look finds nothing newer and downloads nothing.
        _test.DownloadNetwork.Asked.Clear();
        view = await Look();
        Assert.Equal([Index], _test.DownloadNetwork.Asked.Select(uri => uri.AbsoluteUri));
        Assert.Single(view.Import.Finished, outcome => outcome.Source == Download);
    }

    [Fact]
    public async Task A_newer_revision_is_downloaded_from_where_the_newest_one_says()
    {
        await Import(Words("1"));
        var moved = "https://dictionaries.example/moved/words.zip";
        var newer = new YomitanZip { Title = "Words", Revision = "2", IndexUrl = Index, DownloadUrl = moved, Terms = { YomitanZip.Term("猫", "ねこ", string.Empty, "cat") } };
        _test.DownloadNetwork.Files[Index] = Encoding.UTF8.GetBytes(newer.WriteIndex());
        _test.DownloadNetwork.Files[moved] = File.ReadAllBytes(newer.Write(_test.Scratch, "moved.zip"));

        await Look();

        var info = Assert.Single(_test.Dictionaries.Installed).Reader.Info;
        Assert.Equal(("2", moved), (info.Revision, info.DownloadUrl));
    }

    [Fact]
    public async Task A_dictionary_that_cannot_be_asked_is_told_of_and_holds_up_no_other()
    {
        await Import(Words("1"));
        await Import(new YomitanZip { Title = "Lost", IndexUrl = "https://dictionaries.example/lost.json", DownloadUrl = "https://dictionaries.example/lost.zip", Terms = { YomitanZip.Term("犬", "いぬ", string.Empty, "dog") } });
        await Import(new YomitanZip { Title = "Page", IndexUrl = "https://dictionaries.example/page.json", DownloadUrl = "https://dictionaries.example/page.zip", Terms = { YomitanZip.Term("鳥", "とり", string.Empty, "bird") } });
        await Import(new YomitanZip { Title = "Silent", IndexUrl = "https://dictionaries.example/silent.json", DownloadUrl = "https://dictionaries.example/silent.zip", Terms = { YomitanZip.Term("魚", "さかな", string.Empty, "fish") } });
        await Import(new YomitanZip { Title = "Local", IndexUrl = "file:///etc/passwd", DownloadUrl = "https://dictionaries.example/local.zip", Terms = { YomitanZip.Term("虫", "むし", string.Empty, "insect") } });
        _test.DownloadNetwork.Errors["https://dictionaries.example/lost.json"] = HttpStatusCode.NotFound;
        _test.DownloadNetwork.Files["https://dictionaries.example/page.json"] = "<html>Sign in</html>"u8.ToArray();
        _test.DownloadNetwork.Files["https://dictionaries.example/silent.json"] = "{\"title\":\"Silent\",\"format\":3}"u8.ToArray();
        Publish(Words("2", "newer"));

        var view = await Look();

        Assert.Equal(["Lost", "Page", "Silent", "Local"], view.Updates.Problems.Select(problem => problem.Title));
        Assert.Equal("The address answered 404 Not Found.", view.Updates.Problems[0].Error);
        Assert.All(view.Updates.Problems, problem => Assert.NotEmpty(problem.Error));
        Assert.Equal("2", view.Dictionaries[0].Revision);
        Assert.NotNull(view.Updates.Looked);

        // Which dictionaries failed is an administrator's to know.
        _test.SignInAs(administrator: false);
        Assert.Empty((await Controller().GetDictionaries()).Value!.Updates.Problems);
        _test.SignInAs(administrator: true);

        // The next look starts afresh.
        foreach (var item in _test.Dictionaries.Installed.Skip(1).ToList())
        {
            _test.Dictionaries.Remove(item.Reader.Info.Id);
        }

        Assert.Empty((await Look()).Updates.Problems);
    }

    [Fact]
    public async Task The_server_looks_by_itself_once_a_day_unless_that_is_turned_off()
    {
        await Import(new YomitanZip { Title = "Other", Terms = { YomitanZip.Term("猫", "ねこ", string.Empty, "cat") } });
        await _test.DictionaryUpdates.LookWhenDue();
        Assert.Null(_test.Dictionaries.UpdatesChecked);

        await Import(Words("1"));
        Publish(Words("2"));
        await LookWhenDue();
        Assert.Equal("2", _test.Dictionaries.Installed[1].Reader.Info.Revision);

        // Not again before a day has gone by, also not after a restart.
        Publish(Words("3"));
        _test.Time.Advance(DictionaryUpdates.Between - TimeSpan.FromMinutes(1));
        await LookWhenDue();
        Assert.Equal("2", _test.Dictionaries.Installed[1].Reader.Info.Revision);
        using (var restarted = new DictionaryLibrary(Path.Combine(_test.Scratch, "dictionaries"), NullLogger.Instance))
        {
            Assert.Equal(_test.Dictionaries.UpdatesChecked, restarted.UpdatesChecked);
            Assert.True(restarted.AutomaticUpdates);
        }

        var view = (await Controller().PutUpdates(new DictionaryUpdatesSetting { Automatic = false })).Value!;
        Assert.False(view.Updates.Automatic);
        _test.Time.Advance(TimeSpan.FromDays(3));
        await LookWhenDue();
        Assert.Equal("2", _test.Dictionaries.Installed[1].Reader.Info.Revision);
        using (var restarted = new DictionaryLibrary(Path.Combine(_test.Scratch, "dictionaries"), NullLogger.Instance))
        {
            Assert.False(restarted.AutomaticUpdates);
        }

        await Controller().PutUpdates(new DictionaryUpdatesSetting { Automatic = true });
        await LookWhenDue();
        Assert.Equal("3", _test.Dictionaries.Installed[1].Reader.Info.Revision);

        // A clock that was set back does not put the next look off.
        Publish(Words("4"));
        _test.Time.Advance(-TimeSpan.FromDays(30));
        await LookWhenDue();
        Assert.Equal("4", _test.Dictionaries.Installed[1].Reader.Info.Revision);
    }

    [Fact]
    public async Task A_revision_that_is_announced_but_not_there_is_not_fetched_for_ever()
    {
        await Import(Words("1"));
        Publish(Words("2"));
        _test.DownloadNetwork.Files[Download] = File.ReadAllBytes(Words("1").Write(_test.Scratch, "stale.zip"));

        var view = await Look();
        Assert.Equal(("failed", "Revision 2 of Words is announced, but its download still gives revision 1."), (view.Import.State, view.Import.Error));
        Assert.Equal("1", Assert.Single(view.Dictionaries).Revision);
        Assert.Empty(Directory.GetFiles(Path.Combine(_test.Scratch, "dictionary-uploads")));

        for (var day = 0; day < 5; day++)
        {
            _test.Time.Advance(DictionaryUpdates.Between);
            await LookWhenDue();
        }

        Assert.Equal(DictionaryUpdates.TriesForOneNotThere, _test.DownloadNetwork.Asked.Count(uri => uri.AbsoluteUri == Download));

        // The next revision is, and so is this one when an administrator asks.
        Publish(Words("2"));
        await LookWhenDue();
        Assert.Equal("1", Assert.Single(_test.Dictionaries.Installed).Reader.Info.Revision);
        await Look();
        Assert.Equal("2", Assert.Single(_test.Dictionaries.Installed).Reader.Info.Revision);
        Publish(Words("3"));
        _test.Time.Advance(DictionaryUpdates.Between);
        await LookWhenDue();
        Assert.Equal("3", Assert.Single(_test.Dictionaries.Installed).Reader.Info.Revision);
    }

    [Fact]
    public async Task A_dictionary_removed_before_its_newer_revision_is_in_stays_removed()
    {
        await Import(Words("1"));
        var id = _test.Dictionaries.Installed[0].Reader.Info.Id;
        Publish(Words("2"));
        var release = new TaskCompletionSource<string>();
        Assert.True(_test.Dictionaries.TryStartImport("slow.zip", (_, _) => release.Task));
        await Controller().PostUpdates();
        await _test.DictionaryUpdates.Look;

        // A second look does not ask for the same update again.
        await Controller().PostUpdates();
        await _test.DictionaryUpdates.Look;
        Assert.Equal(1, _test.Dictionaries.Import.Waiting);

        Assert.True(_test.Dictionaries.Remove(id));
        release.SetException(new DictionaryFetchException("No such file."));
        await _test.Dictionaries.Job;
        Assert.Empty(_test.Dictionaries.Installed);
        Assert.Equal(DictionaryLibrary.Gone, _test.Dictionaries.Import.Error);
        Assert.DoesNotContain(_test.DownloadNetwork.Asked, uri => uri.AbsoluteUri == Download);

        // Nor when it is removed while the newer one is on its way.
        await Import(Words("1"));
        id = _test.Dictionaries.Installed[0].Reader.Info.Id;
        var newer = Words("2").Write(_test.Scratch, "newer.zip");
        Assert.True(_test.Dictionaries.TryStartImport(
            Download,
            (_, _) =>
            {
                Assert.True(_test.Dictionaries.Remove(id));
                return Task.FromResult(newer);
            },
            updates: id));
        await _test.Dictionaries.Job;
        Assert.Empty(_test.Dictionaries.Installed);
        Assert.Equal(DictionaryLibrary.Gone, _test.Dictionaries.Import.Error);
        Assert.Empty(Directory.GetFiles(Path.Combine(_test.Scratch, "dictionaries"), "*.db"));
    }

    [Fact]
    public async Task A_newer_revision_with_no_room_to_wait_for_its_import_is_told_of()
    {
        await Import(Words("1"));
        Publish(Words("2", "newer"));
        var release = new TaskCompletionSource<string>();
        Assert.True(_test.Dictionaries.TryStartImport("slow.zip", (_, _) => release.Task));
        while (_test.Dictionaries.TryStartImport("waits.zip", (_, _) => throw new DictionaryFetchException("No such file.")))
        {
        }

        await Controller().PostUpdates();
        await _test.DictionaryUpdates.Look;
        var view = (await Controller().GetDictionaries()).Value!;
        Assert.Equal(["Revision 2 is there, but too many imports are waiting. Look again when they are done."], view.Updates.Problems.Select(problem => problem.Error));

        release.SetException(new DictionaryFetchException("No such file."));
        await _test.Dictionaries.Job;
        view = await Look();
        Assert.Empty(view.Updates.Problems);
        Assert.Equal("2", Assert.Single(view.Dictionaries).Revision);
    }

    [Fact]
    public async Task Stop_ends_the_look_too()
    {
        await Import(Words("1"));
        Publish(Words("2"));
        var answer = new TaskCompletionSource();
        _test.DownloadNetwork.Until = answer.Task;

        var started = await Controller().PostUpdates();
        Assert.True(Assert.IsType<DictionariesView>(Assert.IsType<AcceptedResult>(started.Result).Value).Updates.Looking);
        await Controller().DeleteImport();
        await _test.DictionaryUpdates.Look;

        var view = (await Controller().GetDictionaries()).Value!;
        Assert.False(view.Updates.Looking);
        Assert.Null(view.Updates.Looked);
        Assert.Equal("1", Assert.Single(view.Dictionaries).Revision);
    }

    [Fact]
    public async Task A_list_from_before_there_were_updates_is_kept_up_to_date()
    {
        await Import(Words("1"));
        var folder = Path.Combine(_test.Scratch, "dictionaries");
        var id = _test.Dictionaries.Installed[0].Reader.Info.Id;
        File.WriteAllText(Path.Combine(folder, DictionaryLibrary.ListFileName), $"{{\"dictionaries\":[{{\"id\":\"{id}\",\"enabled\":false}}]}}");

        using var library = new DictionaryLibrary(folder, NullLogger.Instance);

        Assert.False(Assert.Single(library.Installed).Enabled);
        Assert.True(library.AutomaticUpdates);
        Assert.Null(library.UpdatesChecked);
    }

    private const string Index = "https://dictionaries.example/words.json";
    private const string Download = "https://dictionaries.example/words.zip";

    private static YomitanZip Words(string revision, string meaning = "to eat", string title = "Words") => new()
    {
        Title = title,
        Revision = revision,
        IndexUrl = Index,
        DownloadUrl = Download,
        Terms = { YomitanZip.Term("食べる", "たべる", "v1", meaning) },
    };

    /// <summary>Puts a revision where its publisher does: what it says of itself, and the zip.</summary>
    private void Publish(YomitanZip zip)
    {
        _test.DownloadNetwork.Files[Index] = Encoding.UTF8.GetBytes(zip.WriteIndex());
        _test.DownloadNetwork.Files[Download] = File.ReadAllBytes(zip.Write(_test.Scratch, "published.zip"));
    }

    private async Task Import(YomitanZip zip)
    {
        var file = zip.Write(_test.Scratch, Guid.NewGuid().ToString("N") + ".zip");
        Assert.True(_test.Dictionaries.TryStartImport("local.zip", (_, _) => Task.FromResult(file), file));
        await _test.Dictionaries.Job;
        Assert.Equal("done", _test.Dictionaries.Import.State);
    }

    private DictionariesController Controller() =>
        new(_test.Build()) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    /// <summary>Asks for a look as the page does, and waits until it and its imports are done.</summary>
    private async Task<DictionariesView> Look()
    {
        Assert.IsType<AcceptedResult>((await Controller().PostUpdates()).Result);
        await _test.DictionaryUpdates.Look;
        await _test.Dictionaries.Job;
        return (await Controller().GetDictionaries()).Value!;
    }

    private async Task LookWhenDue()
    {
        await _test.DictionaryUpdates.LookWhenDue();
        await _test.Dictionaries.Job;
    }
}
