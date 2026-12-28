using System.Globalization;
using System.Text.RegularExpressions;

namespace Cis.Storage;

/// <summary>
/// Numeric filters use invariant full precision, with inclusive endpoints.
/// </summary>
public readonly record struct ColumnCondition(string Op, double First = 0, double Second = 0)
{
	public static ColumnCondition Parse(string text, bool integer = false)
	{
		var input = text.Trim().Replace("≥", ">=").Replace("≤", "<=").Replace("～", "..").Replace("~", "..");
		if (input is "有值" or "无值" or "为空" or "未测" or "计算失败" or "不适用")
			return new(input);
		var match = Regex.Match(input, @"^(>=|<=|<>|!=|=|<|>|区间外|区间内|!)?\s*([-+]?(?:\d+(?:\.\d+)?|\.\d+))\s*(?:\.\.\s*([-+]?(?:\d+(?:\.\d+)?|\.\d+)))?$");
		if (!match.Success)
			throw new FormatException("请输入数值、比较式或闭区间，例如 ≥10、0.75..0.83");
		double Number(int index)
		{
			var n = double.Parse(match.Groups[index].Value, CultureInfo.InvariantCulture);
			if (!double.IsFinite(n) || (integer && Math.Truncate(n) != n))
				throw new FormatException("请使用有限数值，计数列只接受整数");
			return n;
		}
		var op = match.Groups[1].Value;
		var low = Number(2);
		if (match.Groups[3].Success)
		{
			var high = Number(3);
			if (low > high || op is not ("" or "!" or "区间内" or "区间外"))
				throw new FormatException("区间下限不能大于上限，范围请用 .. 分隔");
			return new(op is "!" or "区间外" ? "outside" : "inside", low, high);
		}
		if (op is "区间内" or "区间外" or "!")
			throw new FormatException("请输入完整区间");
		return new(op.Length == 0 ? "=" : op, low);
	}
}
