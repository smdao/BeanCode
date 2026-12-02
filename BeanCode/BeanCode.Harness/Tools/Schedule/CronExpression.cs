using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;
using System.Globalization;
using System.Text.Json;

namespace BeanCode.Harness.Tools;

/// <summary>A 5-field cron expression with lists, ranges and steps (for example "*/15 9-17 * * 1-5").</summary>
internal sealed class CronExpression
{
	readonly HashSet<int> _minutes, _hours, _days, _months, _weekdays;
	readonly bool _anyDay, _anyWeekday;

	CronExpression(HashSet<int> m, HashSet<int> h, HashSet<int> d, HashSet<int> mo, HashSet<int> w, bool anyDay, bool anyWeekday)
	{
		(_minutes, _hours, _days, _months, _weekdays, _anyDay, _anyWeekday) = (m, h, d, mo, w, anyDay, anyWeekday);
	}

	public static bool TryParse(string text, out CronExpression? expression, out string error)
	{
		expression = null;
		var fields = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
		if (fields.Length != 5)
		{
			error = "A cron expression needs 5 fields: minute hour day-of-month month day-of-week, for example \"0 9 * * 1-5\".";
			return false;
		}
		var ranges = new[] { (0, 59), (0, 23), (1, 31), (1, 12), (0, 7) };
		var sets = new HashSet<int>[5];
		for (var i = 0; i < 5; i++)
		{
			if (!TryField(fields[i], ranges[i].Item1, ranges[i].Item2, out sets[i]))
			{
				error = $"Invalid cron field \"{fields[i]}\".";
				return false;
			}
		}
		sets[4] = [.. sets[4].Select(d => d == 7 ? 0 : d)];
		expression = new CronExpression(sets[0], sets[1], sets[2], sets[3], sets[4], fields[2] == "*", fields[4] == "*");
		error = "";
		return true;
	}

	static bool TryField(string field, int min, int max, out HashSet<int> values)
	{
		values = [];
		foreach (var part in field.Split(','))
		{
			var step = 1;
			var range = part;
			var slash = part.IndexOf('/');
			if (slash >= 0)
			{
				if (!int.TryParse(part[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step < 1)
					return false;
				range = part[..slash];
			}
			int from, to;
			if (range == "*")
				(from, to) = (min, max);
			else if (range.Contains('-'))
			{
				var bounds = range.Split('-');
				if (bounds.Length != 2 || !int.TryParse(bounds[0], out from) || !int.TryParse(bounds[1], out to))
					return false;
			}
			else
			{
				if (!int.TryParse(range, NumberStyles.None, CultureInfo.InvariantCulture, out from))
					return false;
				to = slash >= 0 ? max : from;
			}
			if (from < min || to > max || from > to)
				return false;
			for (var v = from; v <= to; v += step)
				values.Add(v);
		}
		return values.Count > 0;
	}

	public bool Matches(DateTime t)
	{
		if (!_minutes.Contains(t.Minute) || !_hours.Contains(t.Hour) || !_months.Contains(t.Month))
			return false;
		var dayOk = _days.Contains(t.Day);
		var weekdayOk = _weekdays.Contains((int)t.DayOfWeek);
		// Like standard cron: when both day fields are restricted, either may match.
		return (_anyDay, _anyWeekday) switch
		{
			(true, true) => true,
			(true, false) => weekdayOk,
			(false, true) => dayOk,
			_ => dayOk || weekdayOk,
		};
	}

	/// <summary>The first matching minute strictly after <paramref name="after"/> (searched up to 4 years ahead).</summary>
	public DateTime? NextAfter(DateTime after)
	{
		var t = new DateTime(after.Year, after.Month, after.Day, after.Hour, after.Minute, 0, after.Kind).AddMinutes(1);
		var limit = t.AddYears(4);
		while (t < limit)
		{
			if (!_months.Contains(t.Month))
			{
				t = new DateTime(t.Year, t.Month, 1, 0, 0, 0, t.Kind).AddMonths(1);
				continue;
			}
			if (!_hours.Contains(t.Hour))
			{
				t = new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0, t.Kind).AddHours(1);
				continue;
			}
			if (Matches(t))
				return t;
			t = t.AddMinutes(1);
		}
		return null;
	}
}
