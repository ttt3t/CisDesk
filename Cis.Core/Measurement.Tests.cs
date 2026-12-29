namespace Cis.Core;

public sealed partial record Measurement
{
	// Judgments are always derived from the requested revision. They never enter the measurement cache.
	public Verdict ItemVerdict(Recipe plan, string id)
	{
		var suite = plan.Tests!;
		var item = suite[id];
		if (item.Mode == "off")
			return new("关闭", "");
		if (!suite.Applies(id, plan.Scene))
			return new("不适用", "");
		var required = item.Mode == "judge" && plan.Scene != "unknown";
		var error = this.ItemErrors.GetValueOrDefault(id, "");
		if (required && !item.Limits.Enabled)
			return new("无效", "未填写判退限值");
		var limits = required ? item.Limits : new Limits();
		var status = (this with { Error = "" }).Judge(limits);
		if (id == "colorShading")
		{
			var corners = this.Corners.Select(c => c.Check(limits)).ToArray();
			var missing = corners.Length != 4 || corners.Any(c => c.Status == "无效");
			status = new(missing ? "无效" : corners.Any(c => c.Status == "FAIL") ? "FAIL" : "PASS",
				string.Join("，", corners.Where(c => c.Reason.Length > 0).Select(c => c.Reason)));
		}
		if (error.Length > 0 || status.Status == "无效")
			return new("无效", string.Join("，", new[] { error, status.Reason }.Where(t => t.Length > 0)));
		return new(required ? status.Status == "FAIL" ? "FAIL" : "PASS" : "仅统计", status.Reason);
	}

	public Verdict JudgePlan(Recipe plan)
	{
		if (!this.Raw || plan.Tests is null)
			return this.Judge(this.Raw ? plan.Limits : plan.Image.Limits);
		var required = TestSuite.Ids.Where(id => plan.Scene != "unknown" && plan.Tests.Applies(id, plan.Scene)
			&& plan.Tests[id].Mode == "judge").Select(id => (id, verdict: this.ItemVerdict(plan, id))).ToArray();
		var status = required.Length == 0 ? "仅统计" : required.Any(x => x.verdict.Status == "无效") ? "无效"
			: required.Any(x => x.verdict.Status == "FAIL") ? "FAIL" : "PASS";
		return new(status, string.Join("，", required.Where(x => x.verdict.Reason.Length > 0)
			.Select(x => $"{TestSuite.Titles[Array.IndexOf(TestSuite.Ids,x.id)]} {x.verdict.Reason}")));
	}
}
