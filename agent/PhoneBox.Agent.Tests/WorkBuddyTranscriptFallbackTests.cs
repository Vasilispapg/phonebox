using System.Text;
using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

[Collection("WorkBuddy names")] // ReadWorkBuddy goes through the static WorkBuddyNames cache (see WorkBuddyNamesTests)
public sealed class WorkBuddyTranscriptFallbackTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("phonebox-workbuddy-tx-").FullName;
    private readonly long _now = 1_800_000_000_000;

    public WorkBuddyTranscriptFallbackTests()
    {
        // the transcript listing is cached for half a minute in a real run; a test writes and reads at once
        SessionMonitor.ForgetWorkBuddyDiscovery();
    }

    /// <summary>A transcript moves to a fixed time: the reader judges the window on the injected clock, so the file's
    /// own time has to be set for the two to agree.</summary>
    private string Write(string workspace, string sessionId, long writtenAt, params string[] records)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "projects", workspace));
        var path = Path.Combine(dir.FullName, sessionId + ".jsonl");
        File.WriteAllText(path, string.Join('\n', records) + "\n", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(writtenAt).UtcDateTime);
        return path;
    }

    private static string Record(string type, string? cwd, string extra = "") =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = type,
            ["sessionId"] = "x",
            ["cwd"] = cwd,
            ["timestamp"] = 1,
        }).TrimEnd('}') + extra + "}";

    // The cwd fixtures use forward slashes: CI runs `dotnet test` on ubuntu and macos too, and there a
    // backslash is an ordinary character of a directory name, not a separator — the fixtures would name a
    // different workspace there than they do on Windows.
    private const string WorkspacePath = "D:/work/2026-12-04-22-14-07";

    /// <summary>The case the fallback exists for: WorkBuddy 5.12 answers a chat while writing no status file at all,
    /// and the row still has to appear — with the id the task list is filed under, so its steps come with it.</summary>
    [Fact]
    public void ATranscriptWithNoStatusFileStillMakesARow()
    {
        var id = "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0";
        Write("d-work-2026-12-04-22-14-07", id, _now - 30_000, Record("message", WorkspacePath));

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("workbuddy:" + id, row.Id);
        Assert.Equal("2026-12-04-22-14-07", row.Project);
        Assert.Equal("2026-12-04-22-14-07", row.Name);
        // a transcript that wrote 30 s ago is a chat mid-answer
        Assert.Equal("busy", row.Status);
        // the transcript holds no session start: the last write is not one,
        // so StartedAt is 0 (unknown) and the phone hides the Started row,
        // while the last write stays the row's last activity
        Assert.Equal(0, row.StartedAt);
        Assert.Equal(_now - 30_000, row.Since);
        // and no Recent flag: that flag is the status files' "the feed stopped",
        // and a transcript row's freshness is its own write time, not a feed
        Assert.Null(row.Recent);
        // and it carries no pid: this reader never saw a process to check
        Assert.Null(row.Pid);
    }

    /// <summary>The row's id is what <see cref="WorkFeed.Progress"/> strips the prefix off to find the steps, so a row
    /// built from a transcript reaches the same folder a row built from a status file would.</summary>
    [Fact]
    public void ATranscriptRowReachesTheSameTaskList()
    {
        var id = "9278a4b6-1c3d-4e5f-8a9b-0c1d2e3f4a5b";
        Write("d-work-proj", id, _now - 20_000, Record("function_call", "D:/work/proj"));
        var steps = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "tasks", id));
        File.WriteAllText(Path.Combine(steps.FullName, "1.json"),
            """{"subject":"Read the driver","status":"completed","updatedAt":1}""");
        File.WriteAllText(Path.Combine(steps.FullName, "2.json"),
            """{"subject":"Write the patch","status":"in_progress","updatedAt":2}""");

        var rows = SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now).ToList();
        var progress = WorkFeed.Progress(rows, show: true, titles: true, _home, steps: true);

        var p = progress["workbuddy:" + id];
        Assert.Equal(2, p.Total);
        Assert.Equal(1, p.Done);
        Assert.Equal("Write the patch", p.Current);
        Assert.Equal(2, p.Steps.Count);
    }

    /// <summary>A status file and a transcript for the same chat are one chat, and the status file wins: it carries a
    /// process this computer can check, which the transcript does not.</summary>
    [Fact]
    public void AStatusFileAndATranscriptForTheSameChatMakeOneRow()
    {
        var id = "11111111-2222-3333-4444-555555555555";
        var dir = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "sessions"));
        // the cwd uses forward slashes: the status row names the chat with Path.GetFileName, and
        // on Linux and macOS a backslash is an ordinary character, not a separator — the fixture
        // would name the chat "D:\work\named" there instead of "named"
        File.WriteAllText(Path.Combine(dir.FullName, "4242.json"),
            $$"""{"pid":4242,"kind":"interactive","sessionId":"{{id}}","cwd":"D:/work/named","startedAt":1,"lastHeartbeat":{{_now}}}""");
        Write("d-work-named", id, _now - 10_000, Record("message", "D:/work/named"));

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, pid => pid == 4242, nowMs: _now));
        Assert.Equal(4242, row.Pid);
        Assert.Equal("named", row.Project);
    }

    /// <summary>The status row's chat is titled by its own transcript before the sidebar snapshot:
    /// both files describe the same chat, and the snapshot catches up on its own save cadence, so
    /// reading it first would name the row with a word the transcript has already replaced. The
    /// status file stays authoritative for the pid and the state; only the name comes from the
    /// fresher source. The cwd here names no workspace display name, or that would win outright.</summary>
    [Fact]
    public void AStatusRowIsNamedByItsTranscriptTitleBeforeTheSnapshot()
    {
        var id = "66666666-7777-8888-9999-aaaaaaaaaaaa";
        var sessions = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "sessions"));
        File.WriteAllText(Path.Combine(sessions.FullName, "4343.json"),
            $$"""{"pid":4343,"kind":"interactive","sessionId":"{{id}}","cwd":"D:/work/titled","startedAt":1,"lastHeartbeat":{{_now}}}""");
        // the snapshot still holds the previous title, as it does until its next save
        var snapshotDir = Path.Combine(_home, ".workbuddy", "6081763b-0ce3-4c1a-b3ae-fa4369c2c3df");
        Directory.CreateDirectory(snapshotDir);
        var snapshot = Path.Combine(snapshotDir, "sidebar-list-snapshot.json");
        File.WriteAllText(snapshot, JsonSerializer.Serialize(new
        {
            version = 3, savedAt = 1L,
            items = new[] { new { id, title = "Old title", kind = "task", state = "idle" } },
        }));
        File.SetLastWriteTimeUtc(snapshot, DateTimeOffset.FromUnixTimeMilliseconds(_now - 60_000).UtcDateTime);
        Write("d-work-titled", id, _now - 10_000,
            Record("message", "D:/work/titled"),
            $$"""{"type":"ai-title","aiTitle":"New title","timestamp":2,"cwd":"D:/work/titled"}""");

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, pid => pid == 4343, nowMs: _now, titles: true));
        Assert.Equal("New title", row.Name);
        Assert.Equal(4343, row.Pid);
    }

    /// <summary>A chat WorkBuddy titled is still named by its workspace folder when you do not
    /// share session titles: the title is the chat's own words, generated from your prompts, so it
    /// must not reach `/api/stream` or `/api/work` on a switch that is off. The rest of the row is
    /// untouched — the same id, the same state — only the name it carries differs.</summary>
    [Fact]
    public void ATitledChatWithTheSwitchOffIsStillNamedByItsFolder()
    {
        var id = "77777777-8888-9999-aaaa-bbbbbbbbbbbb";
        var sessions = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "sessions"));
        File.WriteAllText(Path.Combine(sessions.FullName, "4545.json"),
            $$"""{"pid":4545,"kind":"interactive","sessionId":"{{id}}","cwd":"D:/work/untitled","startedAt":1,"lastHeartbeat":{{_now}}}""");
        // both title sources are present and both would answer, so only the switch can keep them out
        var snapshotDir = Path.Combine(_home, ".workbuddy", "6081763b-0ce3-4c1a-b3ae-fa4369c2c3df");
        Directory.CreateDirectory(snapshotDir);
        var snapshot = Path.Combine(snapshotDir, "sidebar-list-snapshot.json");
        File.WriteAllText(snapshot, JsonSerializer.Serialize(new
        {
            version = 3, savedAt = 1L,
            items = new[] { new { id, title = "Snapshot title", kind = "task", state = "idle" } },
        }));
        Write("d-work-untitled", id, _now - 10_000,
            Record("message", "D:/work/untitled"),
            $$"""{"type":"ai-title","aiTitle":"Transcript title","timestamp":2,"cwd":"D:/work/untitled"}""");

        // the switch off is the default: no titles argument at all
        var off = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, pid => pid == 4545, nowMs: _now));
        Assert.Equal("untitled", off.Name);
        Assert.Equal("untitled", off.Project);
        Assert.Equal("workbuddy:" + id, off.Id);

        // and with it on, the chat's own title is what the row carries
        var on = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, pid => pid == 4545, nowMs: _now, titles: true));
        Assert.Equal("Transcript title", on.Name);
        Assert.Equal("Transcript title", on.Project);
    }

    /// <summary>A transcript row (no status file) with a title is named by it only while titles
    /// are shared, and by its workspace folder when they are not — the same rule the status row
    /// follows, on the other reader.</summary>
    [Fact]
    public void ATranscriptRowsTitleRidesTheSameSwitch()
    {
        var id = "88888888-9999-aaaa-bbbb-cccccccccccc";
        Write("d-work-tail-title", id, _now - 10 * 60 * 1000,
            Record("message", "D:/work/tail-title"),
            $$"""{"type":"ai-title","aiTitle":"Tail title","timestamp":2,"cwd":"D:/work/tail-title"}""");

        var off = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("tail-title", off.Name);

        var on = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now, titles: true));
        Assert.Equal("Tail title", on.Name);
    }

    /// <summary>With no transcript title to be found, the status row still falls back to the
    /// snapshot and then to the folder — the new precedence must not cost those the row's name.</summary>
    [Fact]
    public void AStatusRowWithoutATranscriptTitleStillFallsBackToTheSnapshot()
    {
        var id = "bbbbbbbb-cccc-dddd-eeee-ffffffffffff";
        var sessions = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "sessions"));
        File.WriteAllText(Path.Combine(sessions.FullName, "4444.json"),
            $$"""{"pid":4444,"kind":"interactive","sessionId":"{{id}}","cwd":"D:/work/snapshot","startedAt":1,"lastHeartbeat":{{_now}}}""");
        var snapshotDir = Path.Combine(_home, ".workbuddy", "6081763b-0ce3-4c1a-b3ae-fa4369c2c3df");
        Directory.CreateDirectory(snapshotDir);
        var snapshot = Path.Combine(snapshotDir, "sidebar-list-snapshot.json");
        File.WriteAllText(snapshot, JsonSerializer.Serialize(new
        {
            version = 3, savedAt = 1L,
            items = new[] { new { id, title = "Snapshot title", kind = "task", state = "idle" } },
        }));
        File.SetLastWriteTimeUtc(snapshot, DateTimeOffset.FromUnixTimeMilliseconds(_now - 60_000).UtcDateTime);

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, pid => pid == 4444, nowMs: _now, titles: true));
        Assert.Equal("Snapshot title", row.Name);
    }

    /// <summary>An old chat is history, not a session: WorkBuddy's projects folder holds hundreds of them, and listing
    /// them all would put a week of finished work on the phone.</summary>
    [Fact]
    public void ATranscriptOlderThanTheWindowIsHistory()
    {
        Write("d-work-old", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", _now - 4 * 60 * 60 * 1000, Record("message", "D:/work/old"));
        Assert.Empty(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
    }

    /// <summary>A resumed chat in an old workspace is a live chat: appending to a transcript
    /// updates the file, not the folder, so the folder's own write time says nothing about the
    /// chats inside it — an eviction by folder age would hide this chat for good. The reader
    /// walks every workspace folder and lets the transcripts' own write times decide.</summary>
    [Fact]
    public void AResumedChatInAnOldWorkspaceIsStillListed()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "projects", "d-work-resumed"));
        // the workspace sat untouched for a year (a folder from last December); the touch
        // is what a real run cannot rely on any folder having
        Directory.SetLastWriteTimeUtc(folder.FullName, DateTimeOffset.FromUnixTimeMilliseconds(_now - 365L * 24 * 60 * 60 * 1000).UtcDateTime);
        Write("d-work-resumed", "33333333-4444-5555-6666-777777777777", _now - 30_000, Record("message", "D:/work/resumed"));

        // the discovery cache must hold the same answer a real run's would: a stale
        // listing from before the write would answer for the next half minute
        SessionMonitor.ForgetWorkBuddyDiscovery();

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("workbuddy:33333333-4444-5555-6666-777777777777", row.Id);
    }

    /// <summary>Inside the window but quiet for ten minutes: silence is not the end of the turn —
    /// a long tool call also stops the writes for a while, and the panel rings its finish chime on
    /// busy → idle — so the row stays busy, with no outcome, until the transcript itself ages
    /// out of the three-hour window. It also carries no Recent flag: that flag is the status
    /// files' "the feed stopped", and a quiet transcript is not a dead feed.</summary>
    [Fact]
    public void AQuietTranscriptStaysBusyAndNotStale()
    {
        Write("d-work-quiet", "bbbbbbbb-cccc-dddd-eeee-ffffffffffff", _now - 10 * 60 * 1000, Record("message", "D:/work/quiet"));

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("busy", row.Status);
        Assert.Null(row.Outcome);
        Assert.Null(row.Recent);
        Assert.Equal(_now - 10 * 60 * 1000, row.Heartbeat);
    }

    /// <summary>The cwd is worth naming the chat after: the workspace's display name is what the user gave it, and a
    /// row going through the transcript gets the same name a status file would have produced.</summary>
    [Fact]
    public void TheCwdInsideTheTranscriptNamesTheChat()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".workbuddy"));
        File.WriteAllText(Path.Combine(_home, ".workbuddy", "workspace-display-names.json"), """
            {"version":1,"workspaces":{"d:/work/quarterly":{"path":"D:/work/quarterly","displayName":"Quarterly report"}}}
            """);
        Write("d-work-quarterly", "cccccccc-dddd-eeee-ffff-000000000000", _now - 5_000, Record("message", "D:/work/quarterly"));

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("Quarterly report", row.Name);
        Assert.Equal("Quarterly report", row.Project);
    }

    /// <summary>A transcript with no cwd record anywhere in its tail still names the chat: the folder WorkBuddy filed it
    /// under is the workspace path with its separators turned into dashes.</summary>
    [Fact]
    public void ATranscriptWithNoCwdUsesItsWorkspaceFolder()
    {
        Write("d-work-nocwd", "dddddddd-eeee-ffff-0000-111111111111", _now - 5_000, Record("message", null));

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("d-work-nocwd", row.Project);
    }

    /// <summary>The last line is the append happening right now, so it is allowed to be half-written: the record before
    /// it is the one that describes the turn as it stands, and one broken line must not hide a whole chat.</summary>
    [Fact]
    public void AHalfWrittenLastLineDoesNotHideTheChat()
    {
        Write("d-work-partial", "eeeeeeee-ffff-0000-1111-222222222222", _now - 5_000,
            Record("message", "D:/work/partial"),
            """{"type":"function_call","cwd":"D:/work/partial","arguments":{"half" """);

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("partial", row.Project);
    }

    /// <summary>A file whose name cannot be a path segment under tasks/ is refused here rather than shown as a chat with
    /// no steps and no way to reach them. The unusable candidate sits in a workspace folder beside a usable
    /// sibling transcript, so the test proves the discovery reached that folder and only the id refused the
    /// row — the sibling's row is the one that comes out.</summary>
    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    public void AnUnusableIdIsRefused(string id)
    {
        // "..." and "..jsonl" are legal file names on Windows and nowhere a trailing dot, so the file is
        // written as it is named and the reader's GetFileNameWithoutExtension sees the same id back
        Write("d-work-bad", id, _now - 5_000, Record("message", "D:/work/bad"));
        var usableId = "44444444-5555-6666-7777-888888888888";
        Write("d-work-bad", usableId, _now - 5_000, Record("message", "D:/work/bad"));

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("workbuddy:" + usableId, row.Id);
    }

    /// <summary>A record larger than the tail cap is some blob, not a turn's line: its content is never
    /// decoded, but the chat is not lost — it is named by the workspace folder WorkBuddy filed it under.</summary>
    [Fact]
    public void ARecordLargerThanTheTailBudgetNamesTheChatByItsFolder()
    {
        // one record whose own size outruns the 8 MB tail cap: the reader stops before decoding it
        var blob = """{"type":"message","cwd":"D:/work/huge","blob":"X""" + new string('x', (int)SessionMonitor.MaxWorkBuddyTailBytes) + "\"}";
        Write("d-work-huge", "77777777-8888-9999-0000-111111111111", _now - 5_000, blob);

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("d-work-huge", row.Project);
        Assert.Equal("d-work-huge", row.Name);
        // a row from the folder slug is still a row: the chat keeps its task list and its summary
        Assert.Equal("busy", row.Status);
    }

    /// <summary>A 9 MB last record inside a long transcript is read from its end, and only its end:
    /// the tail cap stops the growth before the record is decoded whole, so the read stays bounded —
    /// and the transcript before the huge record still names the chat, from the smaller records the
    /// window does hold.</summary>
    [Fact]
    public void ANineMegabyteLastRecordIsNotReadWhole()
    {
        // a chat that talked first (its records are small and name the workspace), then one turn
        // appended a 9 MB tool result as its last complete record
        var huge = Record("tool_result", "D:/work/nine", ",\"output\":\"" + new string('x', 9 * 1024 * 1024) + "\"");
        Write("d-work-nine", "88888888-9999-0000-1111-222222222222",
            _now - 30_000,
            Record("message", "D:/work/nine"),
            huge);

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        // the row exists and is named — not by the huge record, which was never decoded
        Assert.Equal("d-work-nine", row.Project);
        Assert.Equal("d-work-nine", row.Name);
        Assert.Equal("busy", row.Status);
    }

    /// <summary>A workspace at the drive root has a cwd that names nothing ("/" trims down to an empty string), so the
    /// chat is named by its workspace folder — and is not dropped for having no name at all.</summary>
    [Fact]
    public void ACwdAtTheDriveRootNamesTheChatByItsFolder()
    {
        Write("d-work-root", "66666666-7777-8888-9999-000000000000", _now - 5_000, Record("message", "/"));

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("d-work-root", row.Project);
        Assert.Equal("d-work-root", row.Name);
    }

    /// <summary>A status folder that exists but cannot be listed is an empty answer from the status
    /// source, not a failure: an exception out of it would be swallowed by the caller's catch
    /// and stop the transcript fallback from answering for the chats at all.</summary>
    [Fact]
    public void AnUnlistableStatusFolderStillLetsTheTranscriptsAnswer()
    {
        if (OperatingSystem.IsWindows()) return; // the folder is made unlistable with a Unix mode
        var sessions = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "sessions")).FullName;
        Write("d-work-locked", "99999999-aaaa-bbbb-cccc-dddddddddddd", _now - 10_000, Record("message", "D:/work/locked"));
        File.SetUnixFileMode(sessions, UnixFileMode.None);
        try
        {
            var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
            Assert.Equal("workbuddy:99999999-aaaa-bbbb-cccc-dddddddddddd", row.Id);
            Assert.Equal("busy", row.Status);
        }
        finally { File.SetUnixFileMode(sessions, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    /// <summary>A record without a cwd does not cost the window the earlier records that carry
    /// one: WorkBuddy writes some records without a cwd, and the walk keeps looking until a
    /// usable cwd is in hand or the window is spent — the display name beats the folder slug.</summary>
    [Fact]
    public void AnEarlierRecordSCwdIsStillFoundAfterACwdlessRecord()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".workbuddy"));
        File.WriteAllText(Path.Combine(_home, ".workbuddy", "workspace-display-names.json"), """
            {"version":1,"workspaces":{"d:/work/quarterly":{"path":"D:/work/quarterly","displayName":"Quarterly report"}}}
            """);
        Write("d-work-quarterly", "abababab-cdcd-eeee-ffff-1234567890ab", _now - 5_000,
            Record("message", "D:/work/quarterly"),
            Record("summary", null));

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("Quarterly report", row.Name);
        Assert.Equal("Quarterly report", row.Project);
    }

    // ---- the turn's own state, read from the transcript's end ----

    /// <summary>A terminal record at the end (WorkBuddy writes an acp-terminal-state after every
    /// turn it sees through) is a finished turn: the row reads completed, its Since is the turn's
    /// end, and the outcome says completed — so a chat that answered ten minutes ago shows what it
    /// is instead of "working" until its transcript ages out of the window.</summary>
    [Fact]
    public void ATranscriptEndingInATerminalRecordReadsCompleted()
    {
        var endedAt = _now - 10 * 60 * 1000;
        Write("d-work-done", "aaaa0000-0000-0000-0000-000000000001", _now - 10 * 60 * 1000,
            Record("message", "D:/work/done"),
            """{"type":"message","role":"assistant","status":"completed","timestamp":1,"cwd":"D:/work/done"}""",
            $$"""{"type":"acp-terminal-state","stopReason":"end_turn","timestamp":{{endedAt}},"cwd":"D:/work/done"}""");

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("completed", row.Status);
        Assert.Equal("completed", row.Outcome);
        Assert.Equal(endedAt, row.Since);
    }

    /// <summary>The transcript's <c>timestamp</c> is written in Unix milliseconds, but nothing in
    /// the record pins the unit, so a transcript whose terminal record carries the same instant in
    /// <em>seconds</em> must still land the row's age in this window and not in 1970. Read as
    /// milliseconds, the value is a 1970 date that passes every "not in the future" test, and the
    /// phone would show a chat as decades stale the moment it answered. The file is written 60 s
    /// after the finish so that the expected age can only come from scaling the stamp: without it,
    /// the unscaled value falls outside the window and Since silently falls back to the file's
    /// write time, and this test would pass with the normalisation removed.</summary>
    [Fact]
    public void ASecondsSizedTimestampIsReadAsSecondsNotMilliseconds()
    {
        var endedAt = _now - 10 * 60 * 1000;
        Write("d-work-seconds", "aaaa0000-0000-0000-0000-000000000006", endedAt + 60_000,
            Record("message", "D:/work/seconds"),
            $$"""{"type":"acp-terminal-state","stopReason":"end_turn","timestamp":{{endedAt / 1000}},"cwd":"D:/work/seconds"}""");

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("completed", row.Status);
        // the scaled value is the instant the record meant, so the age shown is the finish's age
        Assert.Equal(endedAt, row.Since);
    }

    /// <summary>A finish whose stamp falls outside the window the row stands on keeps its word — the
    /// chat did finish, so it must not go back to reading busy — but the age is not a time this
    /// transcript can vouch for, so it falls back to the file's own write. An upper bound alone would
    /// accept a 1970 stamp and show a chat finished decades ago; dropping the finish instead would
    /// tell the phone a finished chat is still working, the lie this reader exists to stop.</summary>
    [Fact]
    public void AFinishOutsideTheWindowKeepsItsStateButNotItsAge()
    {
        // the file went quiet ten minutes ago, so it is past the 90 s a live append needs
        var written = _now - 10 * 60 * 1000;
        Write("d-work-stale", "aaaa0000-0000-0000-0000-000000000007", written,
            Record("message", "D:/work/stale"),
            $$"""{"type":"acp-terminal-state","stopReason":"end_turn","timestamp":{{_now - 5 * 60 * 60 * 1000}},"cwd":"D:/work/stale"}""");

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("completed", row.Status);
        Assert.Equal("completed", row.Outcome);
        // the stamp cannot stand behind this age, so the file's own write does
        Assert.Equal(written, row.Since);
    }

    /// <summary>A turn that died on a provider error leaves no terminal record: its last word is an
    /// assistant message marked incomplete. That, too, is a finish the row can stand on — a turn
    /// that cannot go on is not one still working — but it is not the news a turn WorkBuddy saw
    /// through carries. The status-file path calls this one failed, so this path has to as well:
    /// a provider error reported as completed gives the phone a success label and rings a finish
    /// chime for a turn that never answered.</summary>
    [Fact]
    public void AnIncompleteAssistantMessageIsAFinishThatFailed()
    {
        var endedAt = _now - 10 * 60 * 1000;
        Write("d-work-died", "aaaa0000-0000-0000-0000-000000000002", endedAt,
            Record("function_call", "D:/work/died"),
            $$"""{"type":"message","role":"assistant","status":"incomplete","timestamp":{{endedAt}},"cwd":"D:/work/died"}""");

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("failed", row.Status);
        Assert.Equal("failed", row.Outcome);
        // the turn that failed is still the turn whose end the row's age is
        Assert.Equal(endedAt, row.Since);
    }

    /// <summary>A real WorkBuddy transcript ends a failed turn with an acp-terminal-state whose
    /// stopReason is "error" (not an incomplete message), and its timestamp is a 13-digit Unix
    /// millisecond value. That is still a finish, still failed — the status-file path's word —
    /// and its age is the turn's own end, read in the unit the real record writes.</summary>
    [Fact]
    public void ATerminalStateWithErrorStopReasonIsAFinishThatFailed()
    {
        var endedAt = _now - 10 * 60 * 1000;
        Write("d-work-terminal-error", "aaaa0000-0000-0000-0000-000000000003", endedAt,
            Record("function_call", "D:/work/error"),
            $$"""{"type":"acp-terminal-state","stopReason":"error","timestamp":{{endedAt}},"cwd":"D:/work/error"}""");

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("failed", row.Status);
        Assert.Equal("failed", row.Outcome);
        Assert.Equal(endedAt, row.Since);
    }

    /// <summary>An open tool call at the end is a chat mid-answer, as before: the row stays busy
    /// with no outcome, terminal or not earlier in the file — the newest turn decides.</summary>
    [Fact]
    public void AnOpenToolCallKeepsTheRowBusy()
    {
        Write("d-work-open", "aaaa0000-0000-0000-0000-000000000003", _now - 10 * 60 * 1000,
            Record("message", "D:/work/open"),
            """{"type":"acp-terminal-state","stopReason":"end_turn","timestamp":5,"cwd":"D:/work/open"}""",
            Record("user_prompt", "D:/work/open"),
            Record("function_call", "D:/work/open"));

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("busy", row.Status);
        Assert.Null(row.Outcome);
        // the busy row's age is the file's last write, the only time it speaks of
        Assert.Equal(_now - 10 * 60 * 1000, row.Since);
    }

    /// <summary>A transcript written seconds ago stays busy whatever its end says: the next
    /// turn's records may not have been flushed yet, and a finish announced before the file
    /// settled would ring the panel's chime and go quiet again a frame later.</summary>
    [Fact]
    public void AVeryFreshTranscriptStaysBusyEvenWithATerminalRecord()
    {
        Write("d-work-fresh", "aaaa0000-0000-0000-0000-000000000004", _now - 5_000,
            Record("message", "D:/work/fresh"),
            """{"type":"acp-terminal-state","stopReason":"end_turn","timestamp":5,"cwd":"D:/work/fresh"}""");

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("busy", row.Status);
        Assert.Null(row.Outcome);
        // the busy row's age is the file's last write, never the terminal record's older time
        Assert.Equal(_now - 5_000, row.Since);
    }

    /// <summary>A terminal record older than the bookkeeping write that kept the row busy must not
    /// lend the row its age: the turn ended ten minutes ago, but the file was written five seconds
    /// ago, so the chat is busy now and its Since is now — the phone would otherwise show the age
    /// of an earlier finish while the row reads working.</summary>
    [Fact]
    public void ABusyRowTakesItsSinceFromTheLatestWriteNotAnEarlierFinish()
    {
        Write("d-work-again", "aaaa0000-0000-0000-0000-000000000005", _now - 5_000,
            Record("message", "D:/work/again"),
            $$"""{"type":"acp-terminal-state","stopReason":"end_turn","timestamp":{{_now - 10 * 60 * 1000}},"cwd":"D:/work/again"}""",
            Record("context_usage", "D:/work/again"));

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("busy", row.Status);
        Assert.Null(row.Outcome);
        Assert.Equal(_now - 5_000, row.Since);
    }

    /// <summary>A terminal whose stamp is a string (WorkBuddy sometimes writes an ISO time where the
    /// records around it carry a Unix number) still says this turn ended, but gives no time the row
    /// can stand behind: the row stays busy, with no outcome and the file's own write as its age. The
    /// reverse scan has to stop at this last word — an older numeric terminal from the previous turn
    /// must not lend its finish, or a chat that just announced its end reads as long finished.</summary>
    [Fact]
    public void ATerminalWithAnUnreadableStampKeepsTheTurnBusy()
    {
        var written = _now - 10 * 60 * 1000;
        Write("d-work-unstamped", "aaaa0000-0000-0000-0000-000000000008", written,
            $$"""{"type":"acp-terminal-state","stopReason":"end_turn","timestamp":{{_now - 20 * 60 * 1000}},"cwd":"D:/work/unstamped"}""",
            """{"type":"acp-terminal-state","stopReason":"end_turn","timestamp":"2026-12-09T00:00:00Z","cwd":"D:/work/unstamped"}""");

        var row = Assert.Single(SessionMonitor.ReadWorkBuddy(_home, _ => false, nowMs: _now));
        Assert.Equal("busy", row.Status);
        Assert.Null(row.Outcome);
        // the unusable finish vouches for no age, so the file's write does — not the older terminal
        Assert.Equal(written, row.Since);
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}