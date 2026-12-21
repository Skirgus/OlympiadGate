using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OlympiadGate.Core;

public sealed class GateCatalog : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _issued = new(StringComparer.OrdinalIgnoreCase);

    public GateCatalog(string databasePath, Func<DateTime>? now = null)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _now = now ?? (() => DateTime.Now);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();
        Execute("PRAGMA journal_mode = WAL;");
        Execute("PRAGMA foreign_keys = ON;");
        EnsureSchema();
    }

    public void Dispose() => _connection.Dispose();

    public List<AccountSettings> ListAccounts()
    {
        lock (_gate)
            return ListAccountsCore();
    }

    public void SaveAccount(AccountSettings account)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(account.Sid))
                throw new GateException("Не выбрана учётная запись.");
            if (account.Grade is < 1 or > 11)
                throw new GateException("Класс должен быть от 1 до 11.");
            if (account.DailyGoal is < 1 or > 50)
                throw new GateException("Число задач в день должно быть от 1 до 50.");
            if (account.EasyPerDay is < 0 or > 50 || account.MediumPerDay is < 0 or > 50 || account.HardPerDay is < 0 or > 50)
                throw new GateException("Число задач каждого уровня должно быть от 0 до 50.");
            var planned = account.EasyPerDay + account.MediumPerDay + account.HardPerDay;
            if (planned > 0 && planned != account.DailyGoal)
                throw new GateException("Лёгких, средних и тяжёлых вместе должно быть столько, сколько задач в день.");
            if (account.WrongLimit is < 0 or > 30)
                throw new GateException("Число неверных ответов должно быть от 0 до 30.");
            if (account.AnswerMode is not (AnswerModes.Replace or AnswerModes.Pin))
                throw new GateException("Режим ответов задан неверно.");
            if (account.WarnBelow is < 0 or > 500)
                throw new GateException("Порог предупреждения должен быть от 0 до 500.");

            var newPin = account.NewPin.Trim();
            var pinHash = "";
            var pinSalt = "";
            if (newPin.Length > 0)
            {
                if (newPin.Length is < 4 or > 8 || newPin.Any(ch => ch is < '0' or > '9'))
                    throw new GateException("PIN администратора — от 4 до 8 цифр.");
                (pinHash, pinSalt) = PinSecret.Create(newPin);
            }

            if (account.AnswerMode == AnswerModes.Pin && pinHash.Length == 0 && !HasPin(account.Sid))
                throw new GateException("Для режима «закрыть ввод» задайте PIN администратора.");

            var direction = TextKey.Collapse(account.Direction);
            var olympiad = TextKey.Collapse(account.Olympiad);
            if (account.LockEnabled && direction.Length == 0)
                throw new GateException("Укажите направление.");
            if (direction.Length > 0)
                direction = Canonical("direction", direction);
            if (olympiad.Length > 0)
                olympiad = Canonical("olympiad", olympiad);

            Execute(
                """
                INSERT INTO Accounts(Sid, Username, LockEnabled, Grade, Direction, Olympiad, DailyGoal, EasyPerDay, MediumPerDay, HardPerDay, WrongLimit, WarnBelow, AnswerMode, PinHash, PinSalt)
                VALUES($sid, $username, $lock, $grade, $direction, $olympiad, $goal, $easy, $medium, $hard, $wrong, $warn, $mode, $pinHash, $pinSalt)
                ON CONFLICT(Sid) DO UPDATE SET
                    Username = excluded.Username,
                    LockEnabled = excluded.LockEnabled,
                    Grade = excluded.Grade,
                    Direction = excluded.Direction,
                    Olympiad = excluded.Olympiad,
                    DailyGoal = excluded.DailyGoal,
                    EasyPerDay = excluded.EasyPerDay,
                    MediumPerDay = excluded.MediumPerDay,
                    HardPerDay = excluded.HardPerDay,
                    WrongLimit = excluded.WrongLimit,
                    WarnBelow = excluded.WarnBelow,
                    AnswerMode = excluded.AnswerMode,
                    PinHash = CASE WHEN excluded.PinHash = '' THEN Accounts.PinHash ELSE excluded.PinHash END,
                    PinSalt = CASE WHEN excluded.PinHash = '' THEN Accounts.PinSalt ELSE excluded.PinSalt END
                """,
                ("$sid", account.Sid.Trim()),
                ("$username", string.IsNullOrWhiteSpace(account.Username) ? account.Sid.Trim() : account.Username.Trim()),
                ("$lock", account.LockEnabled ? 1 : 0),
                ("$grade", account.Grade),
                ("$direction", direction),
                ("$olympiad", olympiad),
                ("$goal", account.DailyGoal),
                ("$easy", account.EasyPerDay),
                ("$medium", account.MediumPerDay),
                ("$hard", account.HardPerDay),
                ("$wrong", account.WrongLimit),
                ("$warn", account.WarnBelow),
                ("$mode", account.AnswerMode),
                ("$pinHash", pinHash),
                ("$pinSalt", pinSalt));
        }
    }

    public List<string> ListDirections()
    {
        lock (_gate)
        {
            var list = new List<string>();
            using var command = Command("SELECT Display FROM Names WHERE Kind = 'direction' ORDER BY Display");
            using var reader = command.ExecuteReader();
            while (reader.Read())
                list.Add(reader.GetString(0));
            return list;
        }
    }

    public List<ProblemRecord> ListProblems()
    {
        lock (_gate)
            return ListProblemsCore();
    }

    public long SaveProblem(SaveProblemRequest request)
    {
        lock (_gate)
        {
            var statement = request.Statement?.Trim() ?? "";
            var answers = CleanAnswers(request.Answers);
            var direction = TextKey.Collapse(request.Direction);
            var olympiad = TextKey.Collapse(request.Olympiad);
            var note = request.Note?.Trim() ?? "";
            var hint = request.Hint?.Trim() ?? "";
            var solution = request.Solution?.Trim() ?? "";
            var level = request.Level;
            ValidateProblem(statement, answers, direction, request.Grade, hint, level);
            direction = Canonical("direction", direction);
            if (olympiad.Length > 0)
                olympiad = Canonical("olympiad", olympiad);

            var directionKey = TextKey.NameKey(direction);
            var olympiadKey = TextKey.NameKey(olympiad);
            var statementKey = TextKey.StatementKey(statement);
            var existing = FindProblemId(directionKey, request.Grade, olympiadKey, statementKey);
            if (existing is long other && other != request.Id)
                throw new GateException("Такая задача уже есть в этом направлении.");

            var answersJson = JsonSerializer.Serialize(answers, GateJson.Options);
            if (request.Id > 0)
            {
                var updated = Execute(
                    """
                    UPDATE Problems
                    SET DirectionKey = $directionKey, Direction = $direction, Grade = $grade,
                        OlympiadKey = $olympiadKey, Olympiad = $olympiad, Statement = $statement,
                        StatementKey = $statementKey, AnswersJson = $answers, Note = $note,
                        Hint = $hint, Solution = $solution, Level = $level
                    WHERE Id = $id
                    """,
                    ("$directionKey", directionKey),
                    ("$direction", direction),
                    ("$grade", request.Grade),
                    ("$olympiadKey", olympiadKey),
                    ("$olympiad", olympiad),
                    ("$statement", statement),
                    ("$statementKey", statementKey),
                    ("$answers", answersJson),
                    ("$note", note),
                    ("$hint", hint),
                    ("$solution", solution),
                    ("$level", level),
                    ("$id", request.Id));
                if (updated == 0)
                    throw new GateException("Задача не найдена.");
                return request.Id;
            }

            Execute(
                """
                INSERT INTO Problems(DirectionKey, Direction, Grade, OlympiadKey, Olympiad, Statement, StatementKey, AnswersJson, Note, Hint, Solution, Level, CreatedAt)
                VALUES($directionKey, $direction, $grade, $olympiadKey, $olympiad, $statement, $statementKey, $answers, $note, $hint, $solution, $level, $created)
                """,
                ("$directionKey", directionKey),
                ("$direction", direction),
                ("$grade", request.Grade),
                ("$olympiadKey", olympiadKey),
                ("$olympiad", olympiad),
                ("$statement", statement),
                ("$statementKey", statementKey),
                ("$answers", answersJson),
                ("$note", note),
                ("$hint", hint),
                ("$solution", solution),
                ("$level", level),
                ("$created", _now().ToString("o", CultureInfo.InvariantCulture)));
            return LastInsertId();
        }
    }

    public void DeleteProblem(long id)
    {
        lock (_gate)
        {
            Execute("DELETE FROM Solved WHERE ProblemId = $id", ("$id", id));
            Execute("DELETE FROM Problems WHERE Id = $id", ("$id", id));
        }
    }

    public DirectionAdvice Advise(string sid, string direction, int grade, string olympiad)
    {
        lock (_gate)
        {
            var directionKey = TextKey.NameKey(direction);
            if (directionKey.Length == 0)
                return new DirectionAdvice { DirectionEmpty = true };

            var inDirection = CountRemaining(sid, directionKey, grade, "");
            var olympiadKey = TextKey.NameKey(olympiad);
            var withOlympiad = olympiadKey.Length == 0
                ? inDirection
                : CountRemaining(sid, directionKey, grade, olympiadKey);
            return new DirectionAdvice
            {
                RemainingInDirection = inDirection,
                RemainingWithOlympiad = withOlympiad,
                SuggestClearOlympiad = olympiadKey.Length > 0 && withOlympiad == 0 && inDirection > 0
            };
        }
    }

    public List<StockWarning> Warnings()
    {
        lock (_gate)
        {
            var warnings = new List<StockWarning>();
            foreach (var account in ListAccountsCore())
            {
                if (!account.LockEnabled)
                    continue;
                FillStock(account);
                if (account.Stock == nameof(StockLevel.Ok))
                    continue;
                warnings.Add(new StockWarning
                {
                    Sid = account.Sid,
                    Username = account.Username,
                    Direction = account.Direction,
                    Remaining = account.Remaining,
                    DailyGoal = account.DailyGoal,
                    Stock = account.Stock
                });
            }

            return warnings;
        }
    }

    public AccountSettings Decorate(AccountSettings account)
    {
        lock (_gate)
        {
            FillStock(account);
            return account;
        }
    }

    public LockSnapshot GetLockSnapshot(string sid)
    {
        lock (_gate)
            return SnapshotCore(sid, writeUnlock: true);
    }

    public TaskView? NextProblem(string sid)
    {
        lock (_gate)
        {
            var account = FindAccount(sid);
            var snapshot = SnapshotCore(sid, writeUnlock: true);
            if (!snapshot.ShouldLock || account == null)
            {
                _issued.Remove(sid);
                return null;
            }

            return IssueNext(sid, account);
        }
    }

    public SubmitResult Submit(string sid, long problemId, string answer)
    {
        lock (_gate)
        {
            var account = FindAccount(sid);
            if (!_issued.TryGetValue(sid, out var issued) || issued != problemId)
                return Progress(sid, account, correct: false, missing: true, unlocked: false, next: null);

            var problem = FindProblem(problemId);
            if (problem == null)
            {
                _issued.Remove(sid);
                return Progress(sid, account, correct: false, missing: true, unlocked: false, next: null);
            }

            if (account?.AnswerMode == AnswerModes.Pin && IsOverLimit(sid, problemId, account.WrongLimit))
                return Held(sid, account);

            if (!AnswerMatch.Matches(answer, problem.Answers))
                return WrongAnswer(sid, account, problem);

            Execute(
                "INSERT OR IGNORE INTO Solved(AccountSid, ProblemId, SolvedOn) VALUES($sid, $id, $day)",
                ("$sid", sid),
                ("$id", problemId),
                ("$day", TodayKey()));
            _issued.Remove(sid);

            var today = CountToday(sid);
            var goal = account?.DailyGoal ?? 0;
            var unlocked = HasUnlock(sid) || (goal > 0 && today >= goal);
            if (unlocked)
                EnsureUnlock(sid);

            TaskView? next = null;
            if (!unlocked && account != null)
                next = IssueNext(sid, account);
            return Progress(sid, account, correct: true, missing: false, unlocked: unlocked, next: next);
        }
    }

    public PinResult ReleasePin(string sid, long problemId, string pin)
    {
        lock (_gate)
        {
            var account = FindAccount(sid);
            if (account == null || account.AnswerMode != AnswerModes.Pin || account.WrongLimit <= 0)
                return new PinResult { Released = true, Notice = "Можно отвечать снова." };

            if (!_issued.TryGetValue(sid, out var issued) || issued != problemId)
                return new PinResult { Notice = "Ввод не закрыт." };

            if (!IsOverLimit(sid, problemId, account.WrongLimit))
                return new PinResult { Released = true, Notice = "Можно отвечать снова." };

            if (PinCoolingDown(sid, out var wait))
                return new PinResult { Notice = wait };

            if (!PinMatches(sid, pin.Trim()))
            {
                NotePinFailure(sid);
                return new PinResult { Notice = "Неверный PIN." };
            }

            Execute("DELETE FROM PinGuard WHERE AccountSid = $sid", ("$sid", sid));
            Execute(
                "UPDATE Attempts SET WrongCount = 0 WHERE AccountSid = $sid AND ProblemId = $id AND AttemptOn = $day",
                ("$sid", sid),
                ("$id", problemId),
                ("$day", TodayKey()));
            return new PinResult { Released = true, Notice = "Можно отвечать снова." };
        }
    }

    public void UnlockForToday(string sid)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(sid))
                throw new GateException("Не выбрана учётная запись.");
            EnsureUnlock(sid);
        }
    }

    public int ClearProgress(string sid, bool todayOnly)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(sid))
                throw new GateException("Не выбрана учётная запись.");

            var removed = todayOnly
                ? Execute(
                    "DELETE FROM Solved WHERE AccountSid = $sid AND SolvedOn = $day",
                    ("$sid", sid),
                    ("$day", TodayKey()))
                : Execute("DELETE FROM Solved WHERE AccountSid = $sid", ("$sid", sid));
            if (todayOnly)
            {
                Execute(
                    "DELETE FROM DailyUnlock WHERE AccountSid = $sid AND Day = $day",
                    ("$sid", sid),
                    ("$day", TodayKey()));
                Execute(
                    "DELETE FROM Skipped WHERE AccountSid = $sid AND SkippedOn = $day",
                    ("$sid", sid),
                    ("$day", TodayKey()));
                Execute(
                    "DELETE FROM Attempts WHERE AccountSid = $sid AND AttemptOn = $day",
                    ("$sid", sid),
                    ("$day", TodayKey()));
            }
            else
            {
                Execute("DELETE FROM DailyUnlock WHERE AccountSid = $sid", ("$sid", sid));
                Execute("DELETE FROM Skipped WHERE AccountSid = $sid", ("$sid", sid));
                Execute("DELETE FROM Attempts WHERE AccountSid = $sid", ("$sid", sid));
            }

            Execute("DELETE FROM PinGuard WHERE AccountSid = $sid", ("$sid", sid));
            _issued.Remove(sid);
            return removed;
        }
    }

    public ImportPreview PreviewImport(string json, ImportDefaults defaults)
    {
        lock (_gate)
            return BuildPreview(ImportParser.Parse(json, defaults));
    }

    public ImportCommitResult CommitImport(string json, ImportDefaults defaults, bool updateDuplicates)
    {
        lock (_gate)
        {
            var preview = BuildPreview(ImportParser.Parse(json, defaults));
            var result = new ImportCommitResult();
            using var transaction = _connection.BeginTransaction();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in preview.Rows)
            {
                if (row.Status == "error")
                {
                    result.Errors++;
                    continue;
                }

                var key = DedupKey(row.Direction, row.Grade, row.Olympiad, row.Statement);
                if (!seen.Add(key))
                {
                    result.Skipped++;
                    continue;
                }

                var direction = Canonical("direction", row.Direction);
                var olympiad = row.Olympiad.Length == 0 ? "" : Canonical("olympiad", row.Olympiad);
                var directionKey = TextKey.NameKey(direction);
                var olympiadKey = TextKey.NameKey(olympiad);
                var statementKey = TextKey.StatementKey(row.Statement);
                var existing = FindProblemId(directionKey, row.Grade, olympiadKey, statementKey);
                var answersJson = JsonSerializer.Serialize(row.Answers, GateJson.Options);
                if (existing is long id)
                {
                    if (!updateDuplicates)
                    {
                        result.Skipped++;
                        continue;
                    }

                    Execute(
                        "UPDATE Problems SET AnswersJson = $answers, Note = $note, Hint = $hint, Solution = $solution, Level = $level WHERE Id = $id",
                        ("$answers", answersJson),
                        ("$note", row.Note),
                        ("$hint", row.Hint),
                        ("$solution", row.Solution),
                        ("$level", row.Level),
                        ("$id", id));
                    result.Updated++;
                    continue;
                }

                Execute(
                    """
                INSERT INTO Problems(DirectionKey, Direction, Grade, OlympiadKey, Olympiad, Statement, StatementKey, AnswersJson, Note, Hint, Solution, Level, CreatedAt)
                VALUES($directionKey, $direction, $grade, $olympiadKey, $olympiad, $statement, $statementKey, $answers, $note, $hint, $solution, $level, $created)
                """,
                ("$directionKey", directionKey),
                ("$direction", direction),
                ("$grade", row.Grade),
                ("$olympiadKey", olympiadKey),
                ("$olympiad", olympiad),
                ("$statement", row.Statement.Trim()),
                ("$statementKey", statementKey),
                ("$answers", answersJson),
                ("$note", row.Note),
                ("$hint", row.Hint),
                ("$solution", row.Solution),
                ("$level", row.Level),
                ("$created", _now().ToString("o", CultureInfo.InvariantCulture)));
                result.AddedIds.Add(LastInsertId());
                result.Added++;
            }

            transaction.Commit();
            return result;
        }
    }

    private ImportPreview BuildPreview(List<ImportRow> rows)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.Status == "error")
                continue;

            var key = DedupKey(row.Direction, row.Grade, row.Olympiad, row.Statement);
            if (!seen.Add(key))
            {
                row.Status = "duplicate";
                row.Message = "Повтор в этом файле.";
                continue;
            }

            var existing = FindProblemId(
                TextKey.NameKey(row.Direction),
                row.Grade,
                TextKey.NameKey(row.Olympiad),
                TextKey.StatementKey(row.Statement));
            if (existing != null)
            {
                row.Status = "duplicate";
                row.Message = "Уже есть в банке.";
            }
        }

        return new ImportPreview
        {
            Rows = rows,
            Ready = rows.Count(row => row.Status == "ready"),
            Duplicates = rows.Count(row => row.Status == "duplicate"),
            Errors = rows.Count(row => row.Status == "error")
        };
    }

    private LockSnapshot SnapshotCore(string sid, bool writeUnlock)
    {
        var account = FindAccount(sid);
        if (account == null || !account.LockEnabled)
        {
            return new LockSnapshot
            {
                Direction = account?.Direction ?? "",
                DailyGoal = account?.DailyGoal ?? 0,
                SolvedToday = string.IsNullOrWhiteSpace(sid) ? 0 : CountToday(sid)
            };
        }

        var today = CountToday(sid);
        var unlocked = HasUnlock(sid) || today >= account.DailyGoal;
        if (unlocked && writeUnlock)
            EnsureUnlock(sid);
        var remaining = CountRemaining(sid, TextKey.NameKey(account.Direction), account.Grade, TextKey.NameKey(account.Olympiad));
        return new LockSnapshot
        {
            ShouldLock = !unlocked,
            UnlockedToday = unlocked,
            SolvedToday = today,
            DailyGoal = account.DailyGoal,
            Direction = account.Direction,
            Remaining = remaining,
            Stock = StockRules.Level(remaining, account.DailyGoal, account.WarnBelow).ToString()
        };
    }

    private TaskView? IssueNext(string sid, AccountSettings account, int preferredLevel = 0)
    {
        if (account.AnswerMode == AnswerModes.Pin)
        {
            var held = FindHeld(sid, account);
            if (held != null)
                return held;
        }

        if (preferredLevel is >= Difficulty.Easy and <= Difficulty.Hard)
        {
            foreach (var attempt in SubstituteLevels(preferredLevel))
            {
                var task = PickUnsolved(sid, account, attempt);
                if (task != null)
                    return task;
            }

            _issued.Remove(sid);
            return null;
        }

        foreach (var level in CandidateLevels(sid, account))
        {
            foreach (var attempt in SubstituteLevels(level))
            {
                var task = PickUnsolved(sid, account, attempt);
                if (task != null)
                    return task;
            }
        }

        _issued.Remove(sid);
        return null;
    }

    private List<int> CandidateLevels(string sid, AccountSettings account)
    {
        if (account.EasyPerDay == 0 && account.MediumPerDay == 0 && account.HardPerDay == 0)
            return [Difficulty.Unset];

        var solved = CountSolvedTodayByLevel(sid);
        var levels = new List<int>();
        AddLevel(levels, solved, Difficulty.Easy, account.EasyPerDay);
        AddLevel(levels, solved, Difficulty.Medium, account.MediumPerDay);
        AddLevel(levels, solved, Difficulty.Hard, account.HardPerDay);
        return levels;
    }

    private static int[] SubstituteLevels(int level) => level switch
    {
        Difficulty.Easy => [Difficulty.Easy, Difficulty.Medium, Difficulty.Hard],
        Difficulty.Medium => [Difficulty.Medium, Difficulty.Easy, Difficulty.Hard],
        Difficulty.Hard => [Difficulty.Hard, Difficulty.Medium, Difficulty.Easy],
        _ => [Difficulty.Unset]
    };

    private static void AddLevel(List<int> levels, Dictionary<int, int> solved, int level, int quota)
    {
        if (quota > solved.GetValueOrDefault(level))
            levels.Add(level);
    }

    private Dictionary<int, int> CountSolvedTodayByLevel(string sid)
    {
        var counts = new Dictionary<int, int>();
        using var command = Command(
            """
            SELECT Problems.Level, COUNT(*)
            FROM Solved
            JOIN Problems ON Problems.Id = Solved.ProblemId
            WHERE Solved.AccountSid = $sid AND Solved.SolvedOn = $day
            GROUP BY Problems.Level
            """);
        Add(command, "$sid", sid);
        Add(command, "$day", TodayKey());
        using var reader = command.ExecuteReader();
        while (reader.Read())
            counts[reader.GetInt32(0)] = reader.GetInt32(1);
        return counts;
    }

    private TaskView? FindHeld(string sid, AccountSettings account)
    {
        if (account.WrongLimit <= 0)
            return null;

        using var command = Command(
            """
            SELECT Problems.Id, Problems.Statement, Problems.Hint
            FROM Attempts
            JOIN Problems ON Problems.Id = Attempts.ProblemId
            WHERE Attempts.AccountSid = $sid AND Attempts.AttemptOn = $day AND Attempts.WrongCount > $limit
              AND Problems.DirectionKey = $direction AND Problems.Grade = $grade
              AND ($olympiad = '' OR Problems.OlympiadKey = $olympiad)
              AND NOT EXISTS (
                  SELECT 1 FROM Solved WHERE Solved.ProblemId = Problems.Id AND Solved.AccountSid = $sid)
              AND NOT EXISTS (
                  SELECT 1 FROM Skipped
                  WHERE Skipped.ProblemId = Problems.Id AND Skipped.AccountSid = $sid AND Skipped.SkippedOn = $day)
            ORDER BY Attempts.WrongCount DESC, Problems.Id
            LIMIT 1
            """);
        Add(command, "$sid", sid);
        Add(command, "$day", TodayKey());
        Add(command, "$limit", account.WrongLimit);
        Add(command, "$direction", TextKey.NameKey(account.Direction));
        Add(command, "$grade", account.Grade);
        Add(command, "$olympiad", TextKey.NameKey(account.Olympiad));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var id = reader.GetInt64(0);
        _issued[sid] = id;
        return new TaskView
        {
            Id = id,
            Statement = reader.GetString(1),
            Hint = reader.GetString(2),
            Direction = account.Direction,
            SolvedToday = CountToday(sid),
            DailyGoal = account.DailyGoal,
            NeedsPin = true
        };
    }

    private TaskView? PickUnsolved(string sid, AccountSettings account, int level)
    {
        using var command = Command(
            """
            SELECT Id, Statement, Hint FROM Problems
            WHERE DirectionKey = $direction AND Grade = $grade
              AND ($olympiad = '' OR OlympiadKey = $olympiad)
              AND ($level = 0 OR Level = $level)
              AND NOT EXISTS (
                  SELECT 1 FROM Solved WHERE Solved.ProblemId = Problems.Id AND Solved.AccountSid = $sid)
              AND NOT EXISTS (
                  SELECT 1 FROM Skipped
                  WHERE Skipped.ProblemId = Problems.Id AND Skipped.AccountSid = $sid AND Skipped.SkippedOn = $day)
            ORDER BY RANDOM()
            LIMIT 1
            """);
        Add(command, "$direction", TextKey.NameKey(account.Direction));
        Add(command, "$grade", account.Grade);
        Add(command, "$olympiad", TextKey.NameKey(account.Olympiad));
        Add(command, "$level", level);
        Add(command, "$sid", sid);
        Add(command, "$day", TodayKey());
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var id = reader.GetInt64(0);
        _issued[sid] = id;
        return new TaskView
        {
            Id = id,
            Statement = reader.GetString(1),
            Hint = reader.GetString(2),
            Direction = account.Direction,
            SolvedToday = CountToday(sid),
            DailyGoal = account.DailyGoal
        };
    }

    private SubmitResult WrongAnswer(string sid, AccountSettings? account, ProblemRecord problem)
    {
        var limit = account?.WrongLimit ?? 0;
        if (limit <= 0)
            return Progress(sid, account, correct: false, missing: false, unlocked: false, next: null);

        var wrong = AddWrongAttempt(sid, problem.Id);
        if (wrong <= limit)
            return Progress(sid, account, correct: false, missing: false, unlocked: false, next: null);

        if (account?.AnswerMode == AnswerModes.Pin)
            return Held(sid, account);

        Execute(
            "INSERT OR IGNORE INTO Skipped(AccountSid, ProblemId, SkippedOn) VALUES($sid, $id, $day)",
            ("$sid", sid),
            ("$id", problem.Id),
            ("$day", TodayKey()));
        _issued.Remove(sid);
        var next = account == null ? null : IssueNext(sid, account, problem.Level);
        var notice = next == null
            ? "Слишком много неверных ответов. Другой задачи сейчас нет. Эта останется нерешённой и может попасться в другой день."
            : "Слишком много неверных ответов. Задача сменилась. Пропущенная останется нерешённой и может попасться в другой день.";
        return Progress(sid, account, correct: false, missing: false, unlocked: false, next: next, replaced: true, notice: notice);
    }

    private SubmitResult Held(string sid, AccountSettings? account) =>
        Progress(sid, account, correct: false, missing: false, unlocked: false, next: null, notice: AnswerModes.HeldNotice, needsPin: true);

    private bool IsOverLimit(string sid, long problemId, int limit) =>
        limit > 0 && WrongCount(sid, problemId) > limit;

    private int WrongCount(string sid, long problemId)
    {
        using var command = Command(
            "SELECT WrongCount FROM Attempts WHERE AccountSid = $sid AND ProblemId = $id AND AttemptOn = $day");
        Add(command, "$sid", sid);
        Add(command, "$id", problemId);
        Add(command, "$day", TodayKey());
        var value = command.ExecuteScalar();
        return value == null || value is DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private bool HasPin(string sid)
    {
        using var command = Command("SELECT PinHash FROM Accounts WHERE Sid = $sid");
        Add(command, "$sid", sid.Trim());
        var value = command.ExecuteScalar() as string;
        return !string.IsNullOrEmpty(value);
    }

    private bool PinMatches(string sid, string pin)
    {
        using var command = Command("SELECT PinHash, PinSalt FROM Accounts WHERE Sid = $sid");
        Add(command, "$sid", sid);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return false;
        return PinSecret.Verify(pin, reader.GetString(0), reader.GetString(1));
    }

    private bool PinCoolingDown(string sid, out string notice)
    {
        notice = "";
        using var command = Command("SELECT WaitUntil FROM PinGuard WHERE AccountSid = $sid");
        Add(command, "$sid", sid);
        var value = command.ExecuteScalar() as string;
        if (string.IsNullOrEmpty(value))
            return false;
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var until))
            return false;
        if (until <= _now())
            return false;

        var minutes = Math.Max(1, (int)Math.Ceiling((until - _now()).TotalMinutes));
        notice = $"Слишком много неверных PIN. Подождите {minutes} мин.";
        return true;
    }

    private void NotePinFailure(string sid)
    {
        const int tries = 5;
        var failures = 1;
        var wait = "";
        using (var command = Command("SELECT Failures FROM PinGuard WHERE AccountSid = $sid"))
        {
            Add(command, "$sid", sid);
            var value = command.ExecuteScalar();
            if (value != null && value is not DBNull)
                failures = Convert.ToInt32(value, CultureInfo.InvariantCulture) + 1;
        }

        if (failures >= tries)
        {
            failures = 0;
            wait = _now().AddMinutes(10).ToString("o", CultureInfo.InvariantCulture);
        }

        Execute(
            """
            INSERT INTO PinGuard(AccountSid, Failures, WaitUntil)
            VALUES($sid, $failures, $wait)
            ON CONFLICT(AccountSid) DO UPDATE SET Failures = $failures, WaitUntil = $wait
            """,
            ("$sid", sid),
            ("$failures", failures),
            ("$wait", wait));
    }

    private int AddWrongAttempt(string sid, long problemId)
    {
        Execute(
            """
            INSERT INTO Attempts(AccountSid, ProblemId, AttemptOn, WrongCount)
            VALUES($sid, $id, $day, 1)
            ON CONFLICT(AccountSid, ProblemId, AttemptOn) DO UPDATE SET WrongCount = WrongCount + 1
            """,
            ("$sid", sid),
            ("$id", problemId),
            ("$day", TodayKey()));
        using var command = Command(
            "SELECT WrongCount FROM Attempts WHERE AccountSid = $sid AND ProblemId = $id AND AttemptOn = $day");
        Add(command, "$sid", sid);
        Add(command, "$id", problemId);
        Add(command, "$day", TodayKey());
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private SubmitResult Progress(string sid, AccountSettings? account, bool correct, bool missing, bool unlocked, TaskView? next, bool replaced = false, string notice = "", bool needsPin = false)
    {
        var today = string.IsNullOrWhiteSpace(sid) ? 0 : CountToday(sid);
        return new SubmitResult
        {
            Correct = correct,
            ProblemMissing = missing,
            Unlocked = unlocked || HasUnlock(sid),
            Replaced = replaced,
            NeedsPin = needsPin,
            Notice = notice,
            SolvedToday = today,
            DailyGoal = account?.DailyGoal ?? 0,
            Next = next
        };
    }

    private void FillStock(AccountSettings account)
    {
        if (string.IsNullOrWhiteSpace(account.Direction))
        {
            account.Remaining = 0;
            account.Stock = account.LockEnabled ? nameof(StockLevel.Empty) : nameof(StockLevel.Ok);
            return;
        }

        account.Remaining = CountRemaining(
            account.Sid,
            TextKey.NameKey(account.Direction),
            account.Grade,
            TextKey.NameKey(account.Olympiad));
        account.Stock = StockRules.Level(account.Remaining, account.DailyGoal, account.WarnBelow).ToString();
    }

    private int CountRemaining(string sid, string directionKey, int grade, string olympiadKey)
    {
        using var command = Command(
            """
            SELECT COUNT(*) FROM Problems
            WHERE DirectionKey = $direction AND Grade = $grade
              AND ($olympiad = '' OR OlympiadKey = $olympiad)
              AND NOT EXISTS (
                  SELECT 1 FROM Solved WHERE Solved.ProblemId = Problems.Id AND Solved.AccountSid = $sid)
            """);
        Add(command, "$direction", directionKey);
        Add(command, "$grade", grade);
        Add(command, "$olympiad", olympiadKey);
        Add(command, "$sid", sid ?? "");
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private int CountToday(string sid)
    {
        using var command = Command("SELECT COUNT(*) FROM Solved WHERE AccountSid = $sid AND SolvedOn = $day");
        Add(command, "$sid", sid);
        Add(command, "$day", TodayKey());
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private bool HasUnlock(string sid)
    {
        using var command = Command("SELECT 1 FROM DailyUnlock WHERE AccountSid = $sid AND Day = $day");
        Add(command, "$sid", sid);
        Add(command, "$day", TodayKey());
        return command.ExecuteScalar() != null;
    }

    private void EnsureUnlock(string sid)
    {
        Execute(
            "INSERT OR IGNORE INTO DailyUnlock(AccountSid, Day) VALUES($sid, $day)",
            ("$sid", sid),
            ("$day", TodayKey()));
    }

    private List<AccountSettings> ListAccountsCore()
    {
        var list = new List<AccountSettings>();
        using var command = Command("SELECT Sid, Username, LockEnabled, Grade, Direction, Olympiad, DailyGoal, WarnBelow, EasyPerDay, MediumPerDay, HardPerDay, WrongLimit, AnswerMode, PinHash FROM Accounts ORDER BY Username");
        using var reader = command.ExecuteReader();
        while (reader.Read())
            list.Add(ReadAccount(reader));

        return list;
    }

    private AccountSettings? FindAccount(string sid)
    {
        using var command = Command("SELECT Sid, Username, LockEnabled, Grade, Direction, Olympiad, DailyGoal, WarnBelow, EasyPerDay, MediumPerDay, HardPerDay, WrongLimit, AnswerMode, PinHash FROM Accounts WHERE Sid = $sid");
        Add(command, "$sid", sid);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadAccount(reader) : null;
    }

    private static AccountSettings ReadAccount(SqliteDataReader reader) => new()
    {
        Sid = reader.GetString(0),
        Username = reader.GetString(1),
        LockEnabled = reader.GetInt32(2) != 0,
        Grade = reader.GetInt32(3),
        Direction = reader.GetString(4),
        Olympiad = reader.GetString(5),
        DailyGoal = reader.GetInt32(6),
        WarnBelow = reader.GetInt32(7),
        EasyPerDay = reader.GetInt32(8),
        MediumPerDay = reader.GetInt32(9),
        HardPerDay = reader.GetInt32(10),
        WrongLimit = reader.GetInt32(11),
        AnswerMode = reader.GetInt32(12),
        PinSet = reader.GetString(13).Length > 0
    };

    private List<ProblemRecord> ListProblemsCore()
    {
        var list = new List<ProblemRecord>();
        using var command = Command("SELECT Id, Statement, AnswersJson, Direction, Grade, Olympiad, Note, Hint, Solution, Level FROM Problems ORDER BY Id DESC");
        using var reader = command.ExecuteReader();
        while (reader.Read())
            list.Add(ReadProblem(reader));
        return list;
    }

    private ProblemRecord? FindProblem(long id)
    {
        using var command = Command("SELECT Id, Statement, AnswersJson, Direction, Grade, Olympiad, Note, Hint, Solution, Level FROM Problems WHERE Id = $id");
        Add(command, "$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadProblem(reader) : null;
    }

    private static ProblemRecord ReadProblem(SqliteDataReader reader)
    {
        var answers = JsonSerializer.Deserialize<List<string>>(reader.GetString(2), GateJson.Options) ?? [];
        return new ProblemRecord
        {
            Id = reader.GetInt64(0),
            Statement = reader.GetString(1),
            Answers = answers,
            Direction = reader.GetString(3),
            Grade = reader.GetInt32(4),
            Olympiad = reader.GetString(5),
            Note = reader.GetString(6),
            Hint = reader.GetString(7),
            Solution = reader.GetString(8),
            Level = reader.GetInt32(9)
        };
    }

    private long? FindProblemId(string directionKey, int grade, string olympiadKey, string statementKey)
    {
        using var command = Command(
            """
            SELECT Id FROM Problems
            WHERE DirectionKey = $direction AND Grade = $grade AND OlympiadKey = $olympiad AND StatementKey = $statement
            """);
        Add(command, "$direction", directionKey);
        Add(command, "$grade", grade);
        Add(command, "$olympiad", olympiadKey);
        Add(command, "$statement", statementKey);
        var value = command.ExecuteScalar();
        return value == null || value is DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private string Canonical(string kind, string display)
    {
        var collapsed = TextKey.Collapse(display);
        var key = collapsed.ToLowerInvariant();
        using var select = Command("SELECT Display FROM Names WHERE Kind = $kind AND NameKey = $key");
        Add(select, "$kind", kind);
        Add(select, "$key", key);
        var existing = select.ExecuteScalar() as string;
        if (!string.IsNullOrEmpty(existing))
            return existing;

        Execute(
            "INSERT INTO Names(Kind, NameKey, Display) VALUES($kind, $key, $display)",
            ("$kind", kind),
            ("$key", key),
            ("$display", collapsed));
        return collapsed;
    }

    private string TodayKey() => _now().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private long LastInsertId()
    {
        using var command = Command("SELECT last_insert_rowid()");
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static List<string> CleanAnswers(IEnumerable<string>? answers)
    {
        return (answers ?? [])
            .Select(answer => answer.Trim())
            .Where(answer => answer.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ValidateProblem(string statement, List<string> answers, string direction, int grade, string hint, int level)
    {
        if (statement.Length == 0)
            throw new GateException("Введите условие.");
        if (answers.Count == 0)
            throw new GateException("Укажите хотя бы один ответ.");
        if (direction.Length == 0)
            throw new GateException("Укажите направление.");
        if (grade is < 1 or > 11)
            throw new GateException("Класс должен быть от 1 до 11.");
        if (level is < Difficulty.Unset or > Difficulty.Hard)
            throw new GateException("Уровень должен быть 1, 2 или 3.");
        if (AnswerMatch.Matches(hint, answers))
            throw new GateException("Подсказка не должна совпадать с ответом.");
    }

    private static string DedupKey(string direction, int grade, string olympiad, string statement) =>
        TextKey.NameKey(direction) + "|" + grade.ToString(CultureInfo.InvariantCulture) + "|" + TextKey.NameKey(olympiad) + "|" + TextKey.StatementKey(statement);

    private void EnsureSchema()
    {
        Execute(
            """
            CREATE TABLE IF NOT EXISTS Names (
                Kind TEXT NOT NULL,
                NameKey TEXT NOT NULL,
                Display TEXT NOT NULL,
                PRIMARY KEY (Kind, NameKey)
            );

            CREATE TABLE IF NOT EXISTS Accounts (
                Sid TEXT PRIMARY KEY,
                Username TEXT NOT NULL,
                LockEnabled INTEGER NOT NULL,
                Grade INTEGER NOT NULL,
                Direction TEXT NOT NULL,
                Olympiad TEXT NOT NULL,
                DailyGoal INTEGER NOT NULL,
                EasyPerDay INTEGER NOT NULL DEFAULT 0,
                MediumPerDay INTEGER NOT NULL DEFAULT 0,
                HardPerDay INTEGER NOT NULL DEFAULT 0,
                WrongLimit INTEGER NOT NULL DEFAULT 0,
                WarnBelow INTEGER NOT NULL,
                AnswerMode INTEGER NOT NULL DEFAULT 0,
                PinHash TEXT NOT NULL DEFAULT '',
                PinSalt TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS Problems (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                DirectionKey TEXT NOT NULL,
                Direction TEXT NOT NULL,
                Grade INTEGER NOT NULL,
                OlympiadKey TEXT NOT NULL,
                Olympiad TEXT NOT NULL,
                Statement TEXT NOT NULL,
                StatementKey TEXT NOT NULL,
                AnswersJson TEXT NOT NULL,
                Note TEXT NOT NULL,
                Hint TEXT NOT NULL DEFAULT '',
                Solution TEXT NOT NULL DEFAULT '',
                Level INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL
            );

            CREATE UNIQUE INDEX IF NOT EXISTS UX_Problems_Dedup
            ON Problems(DirectionKey, Grade, OlympiadKey, StatementKey);

            CREATE TABLE IF NOT EXISTS Solved (
                AccountSid TEXT NOT NULL,
                ProblemId INTEGER NOT NULL,
                SolvedOn TEXT NOT NULL,
                PRIMARY KEY (AccountSid, ProblemId)
            );

            CREATE INDEX IF NOT EXISTS IX_Solved_Day ON Solved(AccountSid, SolvedOn);

            CREATE TABLE IF NOT EXISTS DailyUnlock (
                AccountSid TEXT NOT NULL,
                Day TEXT NOT NULL,
                PRIMARY KEY (AccountSid, Day)
            );

            CREATE TABLE IF NOT EXISTS Skipped (
                AccountSid TEXT NOT NULL,
                ProblemId INTEGER NOT NULL,
                SkippedOn TEXT NOT NULL,
                PRIMARY KEY (AccountSid, ProblemId, SkippedOn)
            );

            CREATE TABLE IF NOT EXISTS Attempts (
                AccountSid TEXT NOT NULL,
                ProblemId INTEGER NOT NULL,
                AttemptOn TEXT NOT NULL,
                WrongCount INTEGER NOT NULL,
                PRIMARY KEY (AccountSid, ProblemId, AttemptOn)
            );

            CREATE TABLE IF NOT EXISTS PinGuard (
                AccountSid TEXT PRIMARY KEY,
                Failures INTEGER NOT NULL,
                WaitUntil TEXT NOT NULL
            );
            """);
        EnsureColumn("Problems", "Hint", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("Problems", "Solution", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("Problems", "Level", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("Accounts", "EasyPerDay", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("Accounts", "MediumPerDay", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("Accounts", "HardPerDay", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("Accounts", "WrongLimit", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("Accounts", "AnswerMode", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("Accounts", "PinHash", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("Accounts", "PinSalt", "TEXT NOT NULL DEFAULT ''");
    }

    private void EnsureColumn(string table, string column, string definition)
    {
        using var command = Command($"PRAGMA table_info({table})");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return;
        }

        Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }

    private int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql);
        foreach (var (name, value) in parameters)
            Add(command, name, value);
        return command.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    private static void Add(SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
}
