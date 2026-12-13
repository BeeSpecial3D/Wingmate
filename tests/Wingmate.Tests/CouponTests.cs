using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Wingmate.Core;
using Xunit;

public class CouponTests
{
    private static readonly string RepoFile = Path.Combine("..", "..", "..", "..", "..", "schedule", "coupons.json");
    private static CouponFile Bundled() => Coupons.TryParse(File.ReadAllText(RepoFile), out var err) ?? throw new Exception(err);
    /// <summary>The 1.0.9 code (expired Nov 25, 2026 06:30 UTC), kept for the date and dismissal tests.</summary>
    private static CouponFile Daeva() => Coupons.TryParse("{\"formatVersion\":1,\"version\":\"1\",\"codes\":[{\"code\":\"DAEVADRESSUP\",\"expires\":\"2026-11-25T06:30:00Z\"}]}", out _)!;
    /// <summary>Two made-up codes. Behavior tests use this, not the bundled file, so a live code expiring or a new one being added does not break them.</summary>
    private static CouponFile Pair() => Coupons.TryParse(
        "{\"formatVersion\":1,\"version\":\"1\",\"codes\":["
        + "{\"id\":\"OLD\",\"code\":\"OLDCODE\",\"expires\":\"2027-06-01T07:00:00Z\"},"
        + "{\"id\":\"MID\",\"code\":\"MIDCODE\",\"expires\":\"2027-03-01T07:00:00Z\"}]}", out _)!;

    [Fact] public void BundledList_IncludesThanksAndSeason2_DaevaDressUpRemoved()
    {
        var f = Bundled();
        Assert.Equal(1, f.FormatVersion);
        Assert.True(string.CompareOrdinal(f.Version, "2026-11-25.1") > 0); // newer than the 1.0.10 file, so the app picks this up

        var thanks = Assert.Single(f.Codes, c => c.Id == "THANKSFROMAION2");
        Assert.Equal("THANKSFROMAION2", thanks.Code);
        Assert.Contains("Sync Stone (Unique) x10", thanks.Rewards);
        Assert.Contains("Once per account", thanks.Note);
        Assert.Contains("all servers", thanks.Note);
        Assert.Equal(new DateTime(2027, 3, 3, 7, 0, 0, DateTimeKind.Utc), thanks.ExpiresUtc); // Mar 2, 2027 11 PM PST
        Assert.Equal(DateTimeKind.Utc, thanks.ExpiresUtc!.Value.Kind);

        var season = Assert.Single(f.Codes, c => c.Id == "SEASON2CELEBRATION");
        Assert.Equal("SEASON2CELEBRATION", season.Code);
        Assert.Equal(new DateTime(2027, 3, 11, 7, 0, 0, DateTimeKind.Utc), season.ExpiresUtc); // Mar 10, 2027 11 PM PST
        Assert.Contains("Abyssal Forge Reward Voucher x1", season.Rewards);
        Assert.Contains("Resurrection Spiritstone x25", season.Rewards);
        Assert.Contains("Skin Chest (10 times) x10", season.Rewards);
        Assert.Contains("bound", season.Note);
        Assert.DoesNotContain(f.Codes, c => string.Equals(c.Code, "DAEVADRESSUP", StringComparison.OrdinalIgnoreCase));
    }

    [Fact] public void BundledCodes_DropOutAtTheirOwnExpiry()
    {
        var f = Bundled();
        Assert.Contains(f.Codes, c => c.ExpiresUtc != null); // the live list is dated; this does not assume which code or when
        foreach (var c in f.Codes)
        {
            if (c.ExpiresUtc is not DateTime exp) continue;
            Assert.Contains(Coupons.Active(f, exp.AddSeconds(-1)), x => x.Id == c.Id);
            Assert.DoesNotContain(Coupons.Active(f, exp), x => x.Id == c.Id);
        }
    }

    [Fact] public void BundledList_IsEmbeddedInTheApp()
    {
        var csproj = File.ReadAllText(Path.Combine("..", "..", "..", "..", "..", "src", "Wingmate", "Wingmate.csproj"));
        Assert.Contains("schedule\\coupons.json\" LogicalName=\"coupons.json\"", csproj);
    }

    [Fact] public void OnlineUrl_IsTheRepoRawFile_NextToTheSchedule()
    {
        // the provider is WPF-side; check its constant from the source so the URL never drifts from the repo layout
        var src = File.ReadAllText(Path.Combine("..", "..", "..", "..", "..", "src", "Wingmate", "Core", "CouponProvider.cs"));
        Assert.Contains("\"https://raw.githubusercontent.com/BeeSpecial3D/Wingmate/main/schedule/coupons.json\"", src);
        Assert.Contains("Timeout = TimeSpan.FromSeconds(15)", src);
    }

    [Fact] public void Active_UntilTheExpiryMoment_ThenNever()
    {
        var exp = new DateTime(2027, 3, 1, 7, 0, 0, DateTimeKind.Utc);
        var f = Coupons.TryParse("{\"formatVersion\":1,\"version\":\"1\",\"codes\":[{\"code\":\"ONE\",\"expires\":\"2027-03-01T07:00:00Z\"}]}", out _)!;
        Assert.Single(Coupons.Active(f, exp.AddDays(-10)));
        Assert.Single(Coupons.Active(f, exp.AddSeconds(-1)));
        Assert.Empty(Coupons.Active(f, exp));
        Assert.Empty(Coupons.Active(f, exp.AddDays(30)));
    }

    [Fact] public void New_SkipsDismissed_CaseInsensitive()
    {
        var f = Pair();
        var now = new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(2, Coupons.New(f, new List<string>(), now).Count);
        Assert.Equal(2, Coupons.New(f, null, now).Count);
        Assert.Equal(new[] { "MIDCODE" }, Coupons.New(f, new[] { "OLD" }, now).Select(c => c.Code));
        Assert.Empty(Coupons.New(f, new[] { "old", "mid" }, now));
        Assert.Empty(Coupons.New(f, new List<string>(), new DateTime(2027, 6, 1, 7, 0, 0, DateTimeKind.Utc))); // both expired
    }

    [Fact] public void Popup_ListsEveryActiveCode_WhenAnyIsNew_AndSkipsExpired()
    {
        var f = Pair();
        var now = new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc); // both working
        Assert.Equal(new[] { "OLDCODE", "MIDCODE" }, Coupons.Popup(f, null, now).Select(c => c.Code));
        Assert.Equal(new[] { "OLDCODE", "MIDCODE" }, Coupons.Popup(f, new[] { "OLD" }, now).Select(c => c.Code)); // one already closed: still list both
        Assert.Empty(Coupons.Popup(f, new[] { "old", "MID" }, now)); // both closed: stays quiet

        var afterMid = new DateTime(2027, 4, 1, 0, 0, 0, DateTimeKind.Utc); // MID expired, OLD still working
        Assert.Equal(new[] { "OLDCODE" }, Coupons.Popup(f, null, afterMid).Select(c => c.Code));
        Assert.DoesNotContain(Coupons.Popup(f, new List<string>(), afterMid), c => c.Code == "MIDCODE");
        Assert.Empty(Coupons.Popup(f, new[] { "OLD" }, afterMid)); // the only working code was already closed
    }

    [Fact] public void Popup_AfterRemembering_StaysQuiet_UntilANewCode()
    {
        var now = new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var shown = Coupons.Popup(Pair(), null, now);
        var dismissed = new List<string>();
        Assert.True(Coupons.Remember(dismissed, shown.Select(c => c.Id)));
        Assert.Empty(Coupons.Popup(Pair(), dismissed, now));

        var later = Coupons.TryParse(
            "{\"formatVersion\":1,\"version\":\"2\",\"codes\":["
            + "{\"id\":\"OLD\",\"code\":\"OLDCODE\",\"expires\":\"2027-06-01T07:00:00Z\"},"
            + "{\"id\":\"MID\",\"code\":\"MIDCODE\",\"expires\":\"2027-03-01T07:00:00Z\"},"
            + "{\"id\":\"NEW\",\"code\":\"NEWCODE\",\"expires\":\"2027-08-01T07:00:00Z\"}]}", out _)!;
        var after = new DateTime(2027, 4, 1, 0, 0, 0, DateTimeKind.Utc); // MID has expired
        Assert.Equal(new[] { "OLDCODE", "NEWCODE" }, Coupons.Popup(later, dismissed, after).Select(c => c.Code));
    }

    [Fact] public void StartsLater_NotShownYet()
    {
        var f = Coupons.TryParse("{\"formatVersion\":1,\"version\":\"1\",\"codes\":[{\"code\":\"SOON\",\"starts\":\"2026-12-01T00:00:00Z\"}]}", out _)!;
        Assert.Empty(Coupons.Active(f, new DateTime(2026, 11, 30, 23, 0, 0, DateTimeKind.Utc)));
        Assert.Single(Coupons.Active(f, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Fact] public void NoExpiry_StaysUntilRemoved()
    {
        var f = Coupons.TryParse("{\"formatVersion\":1,\"version\":\"1\",\"codes\":[{\"code\":\"FOREVER\"}]}", out _)!;
        Assert.Single(Coupons.Active(f, new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("No end date announced", Coupons.ExpiryText(f.Codes[0], DateTime.UtcNow));
    }

    [Fact] public void Parse_OffsetsAreConvertedToUtc()
    {
        var f = Coupons.TryParse("{\"formatVersion\":1,\"version\":\"1\",\"codes\":[{\"code\":\"JP\",\"expires\":\"2026-11-25T15:30:00+09:00\"}]}", out _)!;
        Assert.Equal(new DateTime(2026, 11, 25, 6, 30, 0, DateTimeKind.Utc), f.Codes[0].ExpiresUtc);
    }

    [Fact] public void Parse_DropsBadEntries_KeepsGoodOnes()
    {
        var json = "{\"formatVersion\":1,\"version\":\"1\",\"codes\":[null,{\"code\":\"  \"},{\"code\":\"BADDATE\",\"expires\":\"next tuesday\"},"
                 + "{\"code\":\" GOOD \",\"rewards\":[\"A x1\",\" \",null]},{\"id\":\"GOOD\",\"code\":\"DUPLICATE\"},{\"code\":\"" + new string('X', 41) + "\"}]}";
        var f = Coupons.TryParse(json, out var err)!;
        Assert.Equal("", err);
        var c = Assert.Single(f.Codes);
        Assert.Equal("GOOD", c.Code);
        Assert.Equal("GOOD", c.Id);
        Assert.Equal(new[] { "A x1" }, c.Rewards);
        Assert.Null(c.Note);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"formatVersion\":2,\"codes\":[]}")]
    [InlineData("null")]
    public void Parse_RejectsUnreadableFiles(string json)
    {
        Assert.Null(Coupons.TryParse(json, out var err));
        Assert.NotEqual("", err);
    }

    [Fact] public void Parse_EmptyListIsValid()
    {
        var f = Coupons.TryParse("{\"formatVersion\":1,\"version\":\"2\",\"codes\":[]}", out _);
        Assert.NotNull(f);
        Assert.Empty(Coupons.Active(f, DateTime.UtcNow));
    }

    [Fact] public void Parse_IgnoresUnknownFields()
    {
        var f = Coupons.TryParse("{\"formatVersion\":1,\"version\":\"2\",\"_about\":\"x\",\"codes\":[{\"code\":\"A\",\"region\":\"KR\"}]}", out _);
        Assert.Single(f!.Codes);
    }

    [Fact] public void Newer_PicksTheHigherVersion_KeepsFirstOnTie()
    {
        var a = new CouponFile { FormatVersion = 1, Version = "2026-11-14.1" };
        var b = new CouponFile { FormatVersion = 1, Version = "2026-11-20.1" };
        var c = new CouponFile { FormatVersion = 1, Version = "2026-11-14.1" };
        Assert.Same(b, Coupons.Newer(a, b));
        Assert.Same(b, Coupons.Newer(b, a));
        Assert.Same(a, Coupons.Newer(a, c));
        Assert.Same(a, Coupons.Newer(a, null));
        Assert.Same(b, Coupons.Newer(null, b));
    }

    [Fact] public void Remember_AppendsOnce_NeverRemoves()
    {
        var list = new List<string> { "OLD" };
        Assert.True(Coupons.Remember(list, new[] { "NEW", "NEW", "old", " " }));
        Assert.Equal(new[] { "OLD", "NEW" }, list);
        Assert.False(Coupons.Remember(list, new[] { "NEW" }));
    }

    [Fact] public void Remember_CapsVeryLongLists_DroppingOldestFirst()
    {
        var list = Enumerable.Range(0, Coupons.MaxRemembered).Select(i => "C" + i).ToList();
        Coupons.Remember(list, new[] { "LATEST" });
        Assert.Equal(Coupons.MaxRemembered, list.Count);
        Assert.Equal("LATEST", list[^1]);
        Assert.DoesNotContain("C0", list);
    }

    [Fact] public void ExpiryText_InTheUsersZone()
    {
        var c = Daeva().Codes[0];
        var ny = TimeZones.Find("America/New_York", "Eastern Standard Time");
        var t = Coupons.ExpiryText(c, new DateTime(2026, 11, 14, 19, 0, 0, DateTimeKind.Utc), ny);
        Assert.StartsWith("Expires Wed, Nov 25 at 1:30 AM", t);
        var tokyo = TimeZones.Find("Asia/Tokyo", "Tokyo Standard Time");
        Assert.StartsWith("Expires Wed, Nov 25 at 3:30 PM", Coupons.ExpiryText(c, new DateTime(2026, 11, 14, 19, 0, 0, DateTimeKind.Utc), tokyo));
        var la = TimeZones.Find("America/Los_Angeles", "Pacific Standard Time");
        Assert.StartsWith("Expires Tue, Nov 24 at 10:30 PM", Coupons.ExpiryText(c, new DateTime(2026, 11, 14, 19, 0, 0, DateTimeKind.Utc), la));
    }

    [Fact] public void ExpiryText_TodayAndTomorrow()
    {
        var c = Daeva().Codes[0];
        var ny = TimeZones.Find("America/New_York", "Eastern Standard Time");
        Assert.StartsWith("Expires tomorrow at 1:30 AM", Coupons.ExpiryText(c, new DateTime(2026, 11, 24, 20, 0, 0, DateTimeKind.Utc), ny));
        Assert.StartsWith("Expires today at 1:30 AM", Coupons.ExpiryText(c, new DateTime(2026, 11, 25, 5, 30, 0, DateTimeKind.Utc), ny));
    }

    [Fact] public void RedeemPath_IsTheInGameMenuPath()
        => Assert.Equal("Settings > Miscellaneous > Account > Enter Coupon", Coupons.RedeemWhere);

    // ---------------------------------------------------------------- settings
    private static AppSettings Load(string json) { var s = JsonSerializer.Deserialize<AppSettings>(json)!; s.Migrate(); return s; }

    [Fact] public void Settings_OlderFileHasNoDismissedCodes()
    {
        var s = Load("{\"SettingsVersion\":8}");
        Assert.NotNull(s.DismissedCoupons);
        Assert.Empty(s.DismissedCoupons);
    }

    [Fact] public void Settings_DismissedCodes_RoundTrip_AndAreRepaired()
    {
        var s = Load("{\"SettingsVersion\":9,\"DismissedCoupons\":[\"DAEVADRESSUP\",null,\" \",\"daevadressup\",\"OTHER\"]}");
        Assert.Equal(new[] { "DAEVADRESSUP", "OTHER" }, s.DismissedCoupons);
        var again = Load(JsonSerializer.Serialize(s));
        Assert.Equal(new[] { "DAEVADRESSUP", "OTHER" }, again.DismissedCoupons);
        Assert.Empty(Coupons.New(Daeva(), again.DismissedCoupons, new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Fact] public void Settings_NullDismissedList_IsRepaired()
    {
        var s = Load("{\"SettingsVersion\":9,\"DismissedCoupons\":null}");
        Assert.NotNull(s.DismissedCoupons);
    }
}
