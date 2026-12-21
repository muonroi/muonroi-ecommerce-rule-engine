namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Small correct 5-field cron parser (minute hour day-of-month month day-of-week).
/// Supports *, */n, lists (1,15), ranges (9-17) and range steps (9-17/2).
/// Day-of-week 0 and 7 both mean Sunday. When both day-of-month and
/// day-of-week are restricted, standard cron OR semantics apply.
/// Schedules are evaluated in a named timezone (default Asia/Bangkok);
/// next-occurrence search walks minute by minute in local time, which is
/// simple, DST-safe enough for a fixed-offset zone, and bounded (~5 years).
/// </summary>
public sealed class CronSchedule
{
    public const string DefaultTimeZone = "Asia/Bangkok";

    private readonly HashSet<int> _minutes, _hours, _daysOfMonth, _months, _daysOfWeek;
    private readonly bool _domRestricted, _dowRestricted;

    public string Expression { get; }

    private CronSchedule(string expression, HashSet<int> minutes, HashSet<int> hours,
        HashSet<int> dom, HashSet<int> months, HashSet<int> dow, bool domRestricted, bool dowRestricted)
    {
        Expression = expression;
        _minutes = minutes; _hours = hours; _daysOfMonth = dom;
        _months = months; _daysOfWeek = dow;
        _domRestricted = domRestricted; _dowRestricted = dowRestricted;
    }

    public static bool TryParse(string? expression, out CronSchedule? schedule, out string? error)
    {
        schedule = null; error = null;
        if (string.IsNullOrWhiteSpace(expression)) { error = "Chưa có lịch chạy."; return false; }
        string[] fields = expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
        {
            error = "Lịch chạy phải có 5 phần (phút giờ ngày tháng thứ).";
            return false;
        }
        try
        {
            var minutes = ParseField(fields[0], 0, 59, "phút");
            var hours = ParseField(fields[1], 0, 23, "giờ");
            var dom = ParseField(fields[2], 1, 31, "ngày trong tháng");
            var months = ParseField(fields[3], 1, 12, "tháng");
            var dowRaw = ParseField(fields[4], 0, 7, "thứ trong tuần");
            var dow = dowRaw.Select(d => d == 7 ? 0 : d).ToHashSet();
            schedule = new CronSchedule(expression.Trim(), minutes, hours, dom, months, dow,
                fields[2] != "*", fields[4] != "*");
            return true;
        }
        catch (FormatException ex) { error = ex.Message; return false; }
    }

    private static HashSet<int> ParseField(string field, int min, int max, string label)
    {
        var values = new HashSet<int>();
        foreach (string part in field.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string range = part;
            int step = 1;
            int slash = part.IndexOf('/');
            if (slash >= 0)
            {
                range = part[..slash];
                if (!int.TryParse(part[(slash + 1)..], out step) || step <= 0)
                    throw new FormatException($"Bước nhảy lịch chạy ở phần {label} không hợp lệ: '{part}'.");
            }
            int lo, hi;
            if (range == "*") { lo = min; hi = max; }
            else if (range.Contains('-'))
            {
                string[] bits = range.Split('-');
                if (bits.Length != 2 || !int.TryParse(bits[0], out lo) || !int.TryParse(bits[1], out hi))
                    throw new FormatException($"Khoảng lịch chạy ở phần {label} không hợp lệ: '{part}'.");
            }
            else
            {
                if (!int.TryParse(range, out lo))
                    throw new FormatException($"Giá trị lịch chạy ở phần {label} không hợp lệ: '{part}'.");
                hi = slash >= 0 ? max : lo; // "2/5" means from 2 to max every 5
            }
            if (lo < min || hi > max || lo > hi)
                throw new FormatException(
                    $"Giá trị lịch chạy ở phần {label} phải từ {min} đến {max}: '{part}'.");
            for (int v = lo; v <= hi; v += step) values.Add(v);
        }
        if (values.Count == 0)
            throw new FormatException($"Phần {label} của lịch chạy đang trống.");
        return values;
    }

    public bool Matches(DateTime local)
    {
        if (!_minutes.Contains(local.Minute) || !_hours.Contains(local.Hour) ||
            !_months.Contains(local.Month))
            return false;
        bool domMatch = _daysOfMonth.Contains(local.Day);
        bool dowMatch = _daysOfWeek.Contains((int)local.DayOfWeek);
        return (_domRestricted, _dowRestricted) switch
        {
            (true, true) => domMatch || dowMatch,
            (true, false) => domMatch,
            (false, true) => dowMatch,
            _ => true
        };
    }

    /// <summary>Next fire time strictly after <paramref name="fromUtc"/>, returned in UTC.</summary>
    public DateTime? NextOccurrenceUtc(DateTime fromUtc, string timeZoneId = DefaultTimeZone)
    {
        TimeZoneInfo tz = ResolveTimeZone(timeZoneId);
        DateTime localFrom = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc), tz);
        // Start at the next whole minute.
        var candidate = new DateTime(localFrom.Year, localFrom.Month, localFrom.Day,
            localFrom.Hour, localFrom.Minute, 0, DateTimeKind.Unspecified).AddMinutes(1);
        // ~5 years of minutes covers Feb-29 schedules.
        for (int i = 0; i < 5 * 366 * 24 * 60; i++)
        {
            if (Matches(candidate))
                return TimeZoneInfo.ConvertTimeToUtc(
                    DateTime.SpecifyKind(candidate, DateTimeKind.Unspecified), tz);
            candidate = candidate.AddMinutes(1);
        }
        return null;
    }

    public static TimeZoneInfo ResolveTimeZone(string? timeZoneId)
    {
        if (!string.IsNullOrWhiteSpace(timeZoneId))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId); }
            catch (TimeZoneNotFoundException) { /* fall through */ }
            catch (InvalidTimeZoneException) { /* fall through */ }
        }
        try { return TimeZoneInfo.FindSystemTimeZoneById(DefaultTimeZone); }
        catch { return TimeZoneInfo.Utc; }
    }

    /// <summary>Build a cron expression from the Studio's plain-language choices.</summary>
    public static string FromChoices(string? kind, int? everyMinutes, string? time, int? weekday)
    {
        (int hour, int minute) = ParseTime(time);
        return kind switch
        {
            "everyMinutes" => $"*/{Math.Clamp(everyMinutes ?? 30, 1, 59)} * * * *",
            "hourly" => $"{minute} * * * *",
            "weekly" => $"{minute} {hour} * * {Math.Clamp(weekday ?? 1, 0, 6)}",
            _ => $"{minute} {hour} * * *" // daily
        };
    }

    private static (int Hour, int Minute) ParseTime(string? time)
    {
        if (!string.IsNullOrWhiteSpace(time))
        {
            string[] bits = time.Trim().Split(':');
            if (bits.Length == 2 && int.TryParse(bits[0], out int h) && int.TryParse(bits[1], out int m) &&
                h is >= 0 and <= 23 && m is >= 0 and <= 59)
                return (h, m);
        }
        return (9, 0);
    }

    private static readonly string[] WeekdayNamesVi =
        ["Chủ nhật", "thứ 2", "thứ 3", "thứ 4", "thứ 5", "thứ 6", "thứ 7"];

    /// <summary>Plain-Vietnamese description from the Studio choices (not from raw cron).</summary>
    public static string DescribeChoices(string? kind, int? everyMinutes, string? time, int? weekday)
    {
        (int hour, int minute) = ParseTime(time);
        string at = $"{hour:00}:{minute:00}";
        return kind switch
        {
            "everyMinutes" => $"mỗi {Math.Clamp(everyMinutes ?? 30, 1, 59)} phút",
            "hourly" => $"mỗi giờ vào phút thứ {minute}",
            "weekly" => $"hằng tuần {WeekdayNamesVi[Math.Clamp(weekday ?? 1, 0, 6)]} lúc {at}",
            _ => $"hằng ngày lúc {at}"
        };
    }
}
