using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Wingmate.Core;
using Xunit;
using static Old106;

/// <summary>1.0.7, 1.0.9 and 1.0.13 added default weeklies: in new lists, and appended once (append-only) to existing Weeklies.</summary>
public class DefaultWeekliesTests : IDisposable
{
    static readonly string[] Added107 = { "Command Missions (12)", "Abyss Command Missions (20)", "Battlefield (3 wins)", "Subscriber Shop" };
    static readonly string[] Added109 = { "Shugo Festival Season Mission", "Transcendence Season Missions (3)", "Chaotic Outer Reshanta (3h, lv. 45)" };
    static readonly string[] Added113 = { "Clash with the Mighty" };
    static readonly string[] Added = Added107.Concat(Added109).Concat(Added113).ToArray();
    static readonly string[] BaseWeeklies = { "Raids", "Ascension Trial", "Subjugation", "Exploration", "Use Abyss time" };

    readonly string _dir = Path.Combine(Path.GetTempPath(), "wm-weeklies-" + Guid.NewGuid().ToString("N"));
    public DefaultWeekliesTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    string P => Path.Combine(_dir, "checklist.json");

    [Fact] public void Defaults_HaveTheNewWeeklies()
    {
        Assert.Equal(BaseWeeklies.Concat(Added), ChecklistState.DefaultWeeklies);
        Assert.Equal(Added107, ChecklistState.AddedWeeklies107);
        Assert.Equal(Added109, ChecklistState.AddedWeeklies109);
        Assert.Equal(Added113, ChecklistState.AddedWeeklies113);
        var w = ChecklistState.DefaultSection("weekly");
        Assert.Equal(ChecklistState.DefaultWeeklies, w.Items.Select(i => i.Text));
        Assert.Equal(w.Items.Count, w.Items.Select(i => i.Id).Distinct().Count());
    }

    [Fact] public void NewInstall_AndNewCharacter_GetTheNewWeeklies()
    {
        var book = ChecklistBook.Load(Path.Combine(_dir, "missing.json"), "x");
        foreach (var t in Added) Assert.Contains(Weekly(book.Current).Items, i => i.Text == t);
        var c = book.Add("Daeva");
        foreach (var t in Added) Assert.Contains(Weekly(c).Items, i => i.Text == t);
    }

    static ChecklistState Customised()
    {
        var c = Character("Daeva");
        var w = Weekly(c);
        w.Items[1].Done = true;
        w.Items.RemoveAt(4); // the user removed "Use Abyss time"
        w.Items.Add(new ChecklistItem { Text = "My own weekly" });
        return c;
    }

    [Fact] public void ExistingBook_GetsTheNewWeekliesAppendedOnce_RestUntouched()
    {
        var json = BookJson(Customised());
        File.WriteAllText(P, json);
        var before = Weekly(JsonSerializer.Deserialize<ChecklistBook>(json)!.Characters[0]).Items
            .Where(i => i.Text is not ("Artifact Siege" or "Arena of Tactics (3 matches)")).ToList(); // those two move to Events
        var book = ChecklistBook.Load(P, "x");
        Assert.True(book.ListsUpdated);
        var after = Weekly(book.Current).Items;
        Assert.Equal(before.Select(i => (i.Id, i.Text, i.Done)), after.Take(before.Count).Select(i => (i.Id, i.Text, i.Done)));
        Assert.Equal(Added, after.Skip(before.Count).Select(i => i.Text));
        Assert.All(after.Skip(before.Count), i => Assert.False(i.Done));
        Assert.Equal(json, File.ReadAllText(P)); // loading itself writes nothing (the app saves afterwards)
    }

    [Fact] public void RunsOnce_SaveAndLoadAgain_AddsNothingMore()
    {
        File.WriteAllText(P, BookJson(Customised()));
        ChecklistBook.Load(P, "x").Save(P);
        var again = ChecklistBook.Load(P, "x");
        Assert.False(again.ListsUpdated);
        Assert.Equal(new[] { "Raids", "Ascension Trial", "Subjugation", "Exploration", "My own weekly" }.Concat(Added), Weekly(again.Current).Items.Select(i => i.Text));
    }

    [Fact] public void DeletedNewItem_NeverComesBack()
    {
        File.WriteAllText(P, BookJson(Customised()));
        var b = ChecklistBook.Load(P, "x");
        Weekly(b.Current).Items.RemoveAll(i => i.Text == "Subscriber Shop");
        b.Save(P);
        var again = ChecklistBook.Load(P, "x");
        Assert.False(again.ListsUpdated);
        Assert.DoesNotContain(Weekly(again.Current).Items, i => i.Text == "Subscriber Shop");
    }

    [Fact] public void SkipsNamesAlreadyThere_CaseAndSpacesIgnored()
    {
        var c = Character("Daeva");
        var w = Weekly(c);
        w.Items.Insert(0, new ChecklistItem { Text = "  battlefield (3 WINS) ", Done = true });
        w.Items.Add(new ChecklistItem { Text = "Subscriber Shop" });
        File.WriteAllText(P, BookJson(c));
        var items = Weekly(ChecklistBook.Load(P, "x").Current).Items;
        Assert.Single(items, i => i.Text.Trim().Equals("Battlefield (3 wins)", StringComparison.OrdinalIgnoreCase));
        Assert.Single(items, i => i.Text == "Subscriber Shop");
        Assert.True(items[0].Done); Assert.Equal("  battlefield (3 WINS) ", items[0].Text);
        Assert.Equal(new[] { "Command Missions (12)", "Abyss Command Missions (20)" }.Concat(Added109).Concat(Added113), items.Skip(items.Count - 6).Select(i => i.Text));
    }

    [Fact] public void EveryCharacter_GetsIt_HiddenListStaysHidden()
    {
        var a = Character("Daeva"); var b = Character("Second");
        Weekly(b).Hidden = true;
        File.WriteAllText(P, BookJson(a, b));
        var book = ChecklistBook.Load(P, "x");
        foreach (var c in book.Characters) foreach (var t in Added) Assert.Contains(Weekly(c).Items, i => i.Text == t);
        Assert.True(Weekly(book.Characters[1]).Hidden);
    }

    [Fact] public void NewCharacter_IsAlreadyMarked_NoDuplicates()
    {
        var c = ChecklistBook.NewCharacter("Daeva");
        Assert.Contains(ChecklistState.Update107Weeklies, c.AppliedUpdates);
        Assert.Contains(ChecklistState.Update109Weeklies, c.AppliedUpdates);
        Assert.Contains(ChecklistState.Update113Weeklies, c.AppliedUpdates);
        Assert.False(c.PrepareLists());
        Assert.Equal(ChecklistState.DefaultWeeklies, Weekly(c).Items.Select(i => i.Text));
    }

    [Fact] public void LegacySingleList_GetsThemAppendedOnce()
    {
        File.WriteAllText(P, StateJson(Character("x")));
        var book = ChecklistBook.Load(P, "Daeva");
        Assert.Equal(new[] { "Raids", "Ascension Trial", "Subjugation", "Exploration", "Use Abyss time" }.Concat(Added), Weekly(book.Current).Items.Select(i => i.Text));
    }

    [Fact] public void EmptiedWeeklyList_AfterTheUpdate_StaysEmpty()
    {
        var c = ChecklistBook.NewCharacter("Daeva");
        Weekly(c).Items.Clear();
        var b = new ChecklistBook { Characters = { c }, CurrentId = c.Id };
        File.WriteAllText(P, JsonSerializer.Serialize(b));
        Assert.Empty(Weekly(ChecklistBook.Load(P, "x").Current).Items);
    }

    [Fact] public void Existing107Book_GetsOnlyThe109WeekliesAppendedOnce_RestUntouched()
    {
        var c = ChecklistBook.NewCharacter("Daeva");
        c.AppliedUpdates.Remove(ChecklistState.Update109Weeklies);
        Weekly(c).Items.RemoveAll(i => Added109.Contains(i.Text));
        Weekly(c).Items[0].Done = true; // Raids
        Weekly(c).Items.Add(new ChecklistItem { Text = "My own weekly" });
        var json = JsonSerializer.Serialize(new ChecklistBook { Characters = { c }, CurrentId = c.Id });
        File.WriteAllText(P, json);
        var before = Weekly(JsonSerializer.Deserialize<ChecklistBook>(json)!.Characters[0]).Items.ToList();
        var book = ChecklistBook.Load(P, "x");
        Assert.True(book.ListsUpdated);
        var after = Weekly(book.Current).Items;
        Assert.Equal(before.Select(i => (i.Id, i.Text, i.Done)), after.Take(before.Count).Select(i => (i.Id, i.Text, i.Done)));
        Assert.Equal(Added109, after.Skip(before.Count).Select(i => i.Text));
        Assert.All(after.Skip(before.Count), i => Assert.False(i.Done));
        Assert.Contains(ChecklistState.Update107Weeklies, book.Current.AppliedUpdates);
        Assert.Contains(ChecklistState.Update109Weeklies, book.Current.AppliedUpdates);
        Assert.Equal(json, File.ReadAllText(P)); // loading itself writes nothing
    }

    [Fact] public void Deleted109Item_NeverComesBack()
    {
        var c = ChecklistBook.NewCharacter("Daeva");
        c.AppliedUpdates.Remove(ChecklistState.Update109Weeklies);
        Weekly(c).Items.RemoveAll(i => Added109.Contains(i.Text));
        File.WriteAllText(P, JsonSerializer.Serialize(new ChecklistBook { Characters = { c }, CurrentId = c.Id }));
        var b = ChecklistBook.Load(P, "x");
        Weekly(b.Current).Items.RemoveAll(i => i.Text == "Shugo Festival Season Mission");
        b.Save(P);
        var again = ChecklistBook.Load(P, "x");
        Assert.False(again.ListsUpdated);
        Assert.DoesNotContain(Weekly(again.Current).Items, i => i.Text == "Shugo Festival Season Mission");
        Assert.Contains(Weekly(again.Current).Items, i => i.Text == "Transcendence Season Missions (3)");
    }

    /// <summary>A 1.0.12 character: 1.0.7 and 1.0.9 weeklies already applied, no Clash with the Mighty, no Santa quests yet.</summary>
    static ChecklistState As112(string name)
    {
        var c = ChecklistBook.NewCharacter(name);
        c.AppliedUpdates.Remove(ChecklistState.Update113Weeklies);
        Weekly(c).Items.RemoveAll(i => i.Text == "Clash with the Mighty");
        Events(c).Items.RemoveAll(i => i.Id is "ho-ho-holiday-helper-2026" or "a-jolly-winters-dance-2026");
        return c;
    }

    [Fact] public void Existing112Book_GetsClashAppendedOnce_CustomListsChecksAndSettingsUntouched()
    {
        var c = As112("Daeva");
        c.Class = "Templar";
        c.LastDailyReset = new DateTime(2026, 12, 16, 7, 0, 0, DateTimeKind.Utc);
        c.LastWeeklyReset = new DateTime(2026, 12, 16, 7, 0, 0, DateTimeKind.Utc);
        Weekly(c).Items[0].Done = true; // Raids stays checked
        Weekly(c).Items.Add(new ChecklistItem { Text = "My own weekly", Done = true });
        Daily(c).Items[0].Done = true;
        Daily(c).Collapsed = true;
        c.Sections.Add(new ChecklistSection { Kind = "custom", Name = "My list", Hidden = true, Items = { new ChecklistItem { Text = "Keep me", Done = true } } });
        Events(c).Items.Single(i => i.Id == "shugo-festival").Done = true;
        var settingsPath = Path.Combine(_dir, "settings.json");
        const string settings = "{\"SettingsVersion\":9,\"Theme\":\"abyss\",\"Region\":\"NA_East\"}";
        File.WriteAllText(settingsPath, settings);
        var json = JsonSerializer.Serialize(new ChecklistBook { Characters = { c }, CurrentId = c.Id });
        File.WriteAllText(P, json);
        var before = Weekly(JsonSerializer.Deserialize<ChecklistBook>(json)!.Characters[0]).Items.ToList();

        var book = ChecklistBook.Load(P, "x");
        Assert.True(book.ListsUpdated);
        var cur = book.Current;
        var after = Weekly(cur).Items;
        Assert.Equal(before.Select(i => (i.Id, i.Text, i.Done)), after.Take(before.Count).Select(i => (i.Id, i.Text, i.Done)));
        Assert.Equal(Added113, after.Skip(before.Count).Select(i => i.Text));
        Assert.All(after.Skip(before.Count), i => Assert.False(i.Done));
        Assert.Equal("Templar", cur.Class);
        Assert.Equal(c.LastDailyReset, cur.LastDailyReset);
        Assert.Equal(c.LastWeeklyReset, cur.LastWeeklyReset);
        Assert.True(Daily(cur).Collapsed);
        Assert.True(Daily(cur).Items[0].Done);
        var kept = cur.Sections.Single(s => s.IsCustom);
        Assert.Equal("My list", kept.Name);
        Assert.True(kept.Hidden);
        Assert.Equal("Keep me", Assert.Single(kept.Items).Text);
        Assert.True(kept.Items[0].Done);
        Assert.True(Events(cur).Items.Single(i => i.Id == "shugo-festival").Done);
        Assert.False(Events(cur).Items.Single(i => i.Id == "ho-ho-holiday-helper-2026").Done);
        Assert.False(Events(cur).Items.Single(i => i.Id == "a-jolly-winters-dance-2026").Done);
        Assert.Contains(ChecklistState.Update107Weeklies, cur.AppliedUpdates);
        Assert.Contains(ChecklistState.Update109Weeklies, cur.AppliedUpdates);
        Assert.Contains(ChecklistState.Update113Weeklies, cur.AppliedUpdates);
        Assert.Equal(json, File.ReadAllText(P)); // loading itself writes nothing
        Assert.Equal(settings, File.ReadAllText(settingsPath)); // settings are a different file and are not rewritten

        book.Save(P);
        var again = ChecklistBook.Load(P, "x");
        Assert.False(again.ListsUpdated);
        Assert.Single(Weekly(again.Current).Items, i => i.Text == "Clash with the Mighty");
        Assert.True(Weekly(again.Current).Items.Single(i => i.Text == "My own weekly").Done);
        Assert.Equal(settings, File.ReadAllText(settingsPath));
    }

    [Fact] public void Deleted113Item_NeverComesBack()
    {
        var c = As112("Daeva");
        File.WriteAllText(P, JsonSerializer.Serialize(new ChecklistBook { Characters = { c }, CurrentId = c.Id }));
        var b = ChecklistBook.Load(P, "x");
        Weekly(b.Current).Items.RemoveAll(i => i.Text == "Clash with the Mighty");
        b.Save(P);
        var again = ChecklistBook.Load(P, "x");
        Assert.False(again.ListsUpdated);
        Assert.DoesNotContain(Weekly(again.Current).Items, i => i.Text == "Clash with the Mighty");
        Assert.Contains(Weekly(again.Current).Items, i => i.Text == "Chaotic Outer Reshanta (3h, lv. 45)");
    }

    [Fact] public void ClashAlreadyThere_IsNotDuplicated_CaseAndSpacesIgnored()
    {
        var c = As112("Daeva");
        Weekly(c).Items.Insert(2, new ChecklistItem { Text = "  clash with the mighty ", Done = true });
        File.WriteAllText(P, JsonSerializer.Serialize(new ChecklistBook { Characters = { c }, CurrentId = c.Id }));
        var items = Weekly(ChecklistBook.Load(P, "x").Current).Items;
        Assert.Single(items, i => i.Text.Trim().Equals("Clash with the Mighty", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("  clash with the mighty ", items[2].Text);
        Assert.True(items[2].Done);
    }

    [Fact] public void Clash_IsTheLastDefaultWeekly_AndResetsWithWeeklies()
    {
        var c = ChecklistBook.NewCharacter("Daeva");
        var clash = Weekly(c).Items.Single(i => i.Text == "Clash with the Mighty");
        Assert.Equal(clash, Weekly(c).Items[^1]);
        foreach (var i in c.Sections.SelectMany(s => s.Items)) i.Done = true;
        var d0 = new DateTime(2026, 12, 16, 7, 0, 0, DateTimeKind.Utc);
        ResetLogic.Apply(c, d0, d0); // first run records the boundary
        ResetLogic.Apply(c, d0.AddDays(1), d0); // daily reset only
        Assert.True(clash.Done);
        Assert.All(Daily(c).Items, i => Assert.False(i.Done));
        ResetLogic.Apply(c, d0.AddDays(7), d0.AddDays(7));
        Assert.False(clash.Done);
        Assert.All(Weekly(c).Items, i => Assert.False(i.Done));
    }
}
