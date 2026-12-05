using System;
using System.Collections.Generic;
using System.Linq;
using AgentEyes.LiveNames;
using Xunit;

namespace AgentEyes.Tests
{
    /// <summary>
    /// Issue #270: the "slow and sparse" card rules, against a fake clock. Each test drives the rules
    /// the way the finder loop does - Offer what a name-finding call returned, then Tick.
    /// </summary>
    public class LiveNamesRulesTests
    {
        private double _now;
        private NameCardRules NewRules() => new(() => _now);

        private static KnownName Known(string name) =>
            new() { Name = name, About = "from before", MeetingStartLocal = new DateTime(2026, 12, 5, 9, 30, 0) };

        [Fact]
        public void Tick_UnconfirmedSingleMention_IsNotShown()
        {
            var rules = NewRules();
            rules.Offer("Acme", "a supplier", new[] { 1 }, 3, known: null);

            _now = 500;
            Assert.Null(rules.Tick());
            Assert.Empty(rules.Visible);
            Assert.Null(rules.Candidates.Single().ConfirmedAtSeconds);
        }

        [Fact]
        public void Tick_SameMentionReportedTwice_IsStillOnePieceAndNotShown()
        {
            var rules = NewRules();
            rules.Offer("Acme", "", new[] { 4 }, 3, null);
            rules.Offer("acme", "", new[] { 4 }, 3, null);   // the same piece, another call

            Assert.Null(rules.Tick());
            Assert.Single(rules.Candidates.Single().Pieces);
        }

        [Fact]
        public void Tick_SecondMentionInAnotherPiece_IsShown()
        {
            var rules = NewRules();
            rules.Offer("Acme", "a supplier", new[] { 1 }, 3, null);
            _now = 40;
            rules.Offer("Acme", "", new[] { 7 }, 41, null);

            var card = rules.Tick();
            Assert.NotNull(card);
            Assert.Equal("Acme", card!.Name);
            Assert.Equal("a supplier", card.About);
            Assert.Equal("this meeting", card.Source);
            Assert.Equal(40, card.ShownAtSeconds);
        }

        [Fact]
        public void Tick_KnownNameSingleMention_IsShownWithItsEarlierMeeting()
        {
            var rules = NewRules();
            rules.Offer("Contoso", "", new[] { 2 }, 5, Known("Contoso"));

            var card = rules.Tick();
            Assert.NotNull(card);
            Assert.Equal("earlier meeting 09:30", card!.Source);
            Assert.Equal("from before", card.About);   // the known line fills an empty one
        }

        [Fact]
        public void Tick_TwoConfirmedWithinAMinute_AreShownSixtySecondsApart()
        {
            var rules = NewRules();
            _now = 100;
            rules.Offer("Acme", "", new[] { 1, 2 }, 90, null);
            rules.Offer("Globex", "", new[] { 3, 4 }, 95, null);

            Assert.Equal("Acme", rules.Tick()!.Name);
            _now = 159.9;
            Assert.Null(rules.Tick());
            _now = 160;
            var second = rules.Tick();
            Assert.NotNull(second);
            Assert.Equal("Globex", second!.Name);
            Assert.Equal(60, second.ShownAtSeconds - rules.AllShown[0].ShownAtSeconds);
        }

        [Fact]
        public void Tick_SixthCard_DropsTheOldest()
        {
            var rules = NewRules();
            string[] names = { "A1", "B2", "C3", "D4", "E5", "F6" };
            for (int i = 0; i < names.Length; i++)
            {
                rules.Offer(names[i], "", new[] { 10 * i, 10 * i + 1 }, _now, null);
                Assert.NotNull(rules.Tick());
                _now += 60;
            }

            Assert.Equal(5, rules.Visible.Count);
            Assert.Equal(new[] { "F6", "E5", "D4", "C3", "B2" }, rules.Visible.Select(c => c.Name));   // newest first
            Assert.Equal(6, rules.AllShown.Count);
        }

        [Fact]
        public void Tick_RepeatedName_IsNeverShownTwice()
        {
            var rules = NewRules();
            rules.Offer("Acme", "", new[] { 1, 2 }, 0, null);
            Assert.NotNull(rules.Tick());

            // Heard again, in new pieces, in any spelling of case and punctuation - and later, after
            // enough other cards to push it off the screen.
            _now = 60;
            rules.Offer("ACME.", "", new[] { 8, 9 }, 59, null);
            for (int i = 0; i < 6; i++)
            {
                rules.Offer("Other" + i, "", new[] { 100 + 2 * i, 101 + 2 * i }, _now, null);
                rules.Tick();
                _now += 60;
            }
            rules.Offer("Acme", "", new[] { 50, 51 }, _now, null);
            rules.Tick();

            Assert.Equal(1, rules.AllShown.Count(c => NameCardRules.Key(c.Name) == "acme"));
            Assert.Equal(0, rules.PendingCount);
        }

        [Fact]
        public void Tick_NothingConfirmed_ReturnsNull()
        {
            Assert.Null(NewRules().Tick());
        }

        [Theory]
        [InlineData("Acme Corp.", "acme corp")]
        [InlineData("  ACME   corp ", "acme corp")]
        [InlineData("\"Globex\"", "globex")]
        public void Key_CaseSpacingAndPunctuation_DoNotMakeTwoNames(string name, string key)
        {
            Assert.Equal(key, NameCardRules.Key(name));
        }

        // ---- the status line ------------------------------------------------------------------

        [Theory]
        [InlineData(LiveNamesState.Starting, null, "Starting...")]
        [InlineData(LiveNamesState.Downloading, null, "Downloading speech model...")]
        [InlineData(LiveNamesState.Listening, null, "Listening")]
        [InlineData(LiveNamesState.Listening, 1.26, "Listening - 1.3 s behind")]
        [InlineData(LiveNamesState.Failed, null, "Stopped")]
        public void StatusLine_EachState_SaysWhatIsHappening(string state, double? lag, string expected)
        {
            Assert.Equal(expected, LiveNamesText.StatusLine(state, lag));
        }

        [Fact]
        public void StatusLine_UnknownState_Throws()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => LiveNamesText.StatusLine("nonsense", null));
        }
    }

    /// <summary>Issue #270: which earlier recordings the known-names call reads.</summary>
    public class LiveNamesKnownWindowTests
    {
        private static readonly DateTime Now = new(2026, 12, 5, 15, 0, 0, DateTimeKind.Utc);

        private static EarlierRecording Rec(string dir, double hoursAgo) =>
            new() { Dir = dir, StartedUtc = Now.AddHours(-hoursAgo) };

        [Fact]
        public void SelectWindow_ElevenHoursBefore_IsIncluded()
        {
            var picked = KnownNamesSource.SelectWindow(new[] { Rec(@"C:\rec\a", 11) }, Now, @"C:\rec\current", 12);
            Assert.Single(picked);
        }

        [Fact]
        public void SelectWindow_ThirteenHoursBefore_IsExcluded()
        {
            var picked = KnownNamesSource.SelectWindow(new[] { Rec(@"C:\rec\a", 13) }, Now, @"C:\rec\current", 12);
            Assert.Empty(picked);
        }

        [Fact]
        public void SelectWindow_CurrentRecording_IsExcluded()
        {
            var all = new[] { Rec(@"C:\rec\current", 0), Rec(@"C:\rec\a", 1) };
            var picked = KnownNamesSource.SelectWindow(all, Now, @"C:\rec\current\", 12);
            Assert.Equal(new[] { @"C:\rec\a" }, picked.Select(r => r.Dir));
        }

        [Fact]
        public void SelectWindow_Several_AreNewestFirst()
        {
            var all = new[] { Rec(@"C:\rec\old", 10), Rec(@"C:\rec\new", 2), Rec(@"C:\rec\mid", 5) };
            var picked = KnownNamesSource.SelectWindow(all, Now, null, 12);
            Assert.Equal(new[] { @"C:\rec\new", @"C:\rec\mid", @"C:\rec\old" }, picked.Select(r => r.Dir));
        }

        [Fact]
        public void ParseResponse_ValidAnswer_NamesCarryTheirMeetingStart()
        {
            var earlier = new List<EarlierTranscript>
            {
                new() { Recording = Rec(@"C:\rec\a", 2), Text = "..." },
                new() { Recording = Rec(@"C:\rec\b", 5), Text = "..." },
            };
            string body = LiveNamesTestChat.Answer(
                "{\"names\":[{\"name\":\"Contoso\",\"about\":\"a customer\",\"meeting\":2},"
                + "{\"name\":\"Bad\",\"about\":\"\",\"meeting\":9}]}");

            var names = KnownNamesSource.ParseResponse(body, earlier);

            var only = Assert.Single(names);   // meeting 9 does not exist: left out, not guessed
            Assert.Equal("Contoso", only.Name);
            Assert.Equal(Now.AddHours(-5).ToLocalTime(), only.MeetingStartLocal);
        }

        [Fact]
        public void ParseResponse_MeetingAsString_IsRead()
        {
            var earlier = new List<EarlierTranscript> { new() { Recording = Rec(@"C:ec", 2), Text = "..." } };
            string body = LiveNamesTestChat.Answer("{\"names\":[{\"name\":\"Contoso\",\"about\":\"x\",\"meeting\":\"1\"}, 7]}");

            Assert.Equal("Contoso", Assert.Single(KnownNamesSource.ParseResponse(body, earlier)).Name);
        }

        [Fact]
        public void ParseResponse_NotJson_ThrowsUsage()
        {
            Assert.Throws<UsageException>(() =>
                KnownNamesSource.ParseResponse(LiveNamesTestChat.Answer("sorry, no"), new List<EarlierTranscript>()));
        }
    }

    /// <summary>Issue #270: reading the name-finding answer.</summary>
    public class LiveNamesFinderTests
    {
        [Fact]
        public void ParseResponse_LinesOutsideTheBatch_AreDroppedWithTheirName()
        {
            string body = LiveNamesTestChat.Answer(
                "```json\n{\"names\":[{\"name\":\"Acme\",\"about\":\"a supplier\",\"kind\":\"company\",\"lines\":[3,99]},"
                + "{\"name\":\"Ghost\",\"about\":\"\",\"lines\":[99]}]}\n```");

            var found = NameFinder.ParseResponse(body, new[] { 3, 4 });

            var acme = Assert.Single(found);
            Assert.Equal("Acme", acme.Name);
            Assert.Equal(new[] { 3 }, acme.Pieces);
            Assert.Equal("company", acme.Kind);
        }

        [Fact]
        public void ParseResponse_OneBadlyTypedElement_CostsOnlyThatElement()
        {
            string body = LiveNamesTestChat.Answer(
                "{\"names\":[{\"name\":\"Acme\",\"lines\":[\"3\",null,4.5]},"
                + "{\"name\":42,\"lines\":[3]}, null, \"x\","
                + "{\"name\":\"Globex\",\"lines\":[4]}]}");

            var found = NameFinder.ParseResponse(body, new[] { 3, 4 });

            Assert.Equal(new[] { "Acme", "Globex" }, found.Select(f => f.Name));
            Assert.Equal(new[] { 3 }, found[0].Pieces);
        }

        [Fact]
        public void ParseResponse_EmptyList_IsNoNames()
        {
            Assert.Empty(NameFinder.ParseResponse(LiveNamesTestChat.Answer("{\"names\":[]}"), new[] { 1 }));
        }

        [Fact]
        public void ParseResponse_MalformedContent_ThrowsUsage()
        {
            Assert.Throws<UsageException>(() => NameFinder.ParseResponse(LiveNamesTestChat.Answer("{\"nope\":1}"), new[] { 1 }));
        }

        [Fact]
        public void BuildRequestBody_CarriesNumberedLinesKnownAndShownNames()
        {
            var pieces = new[]
            {
                new LivePiece { Id = 7, Stream = "them", Text = "we spoke to Acme" },
            };
            var known = new[] { new KnownName { Name = "Contoso", About = "a customer" } };

            string body = NameFinder.BuildRequestBody(pieces, known, new[] { "Globex" }, new[] { "Initech" }, "m");

            Assert.Contains("[7] them: we spoke to Acme", body);
            Assert.Contains("- Contoso: a customer", body);
            Assert.Contains("- Globex", body);
            Assert.Contains("- Initech", body);
        }
    }

    /// <summary>A chat-completions answer around some content, the shape DevThrottle returns.</summary>
    internal static class LiveNamesTestChat
    {
        public static string Answer(string content) =>
            System.Text.Json.JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { role = "assistant", content } } },
            });
    }
}
