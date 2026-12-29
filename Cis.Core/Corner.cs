namespace Cis.Core;

public sealed record Corner(string Name, double? Rg, double? Bg, double? RegionRg = null, double? RegionBg = null,
	double? CenterRg = null, double? CenterBg = null, Area? Rect = null)
{
	public static readonly string[] Names = [ "TL", "TR", "BL", "BR" ];

	public static Corner[] From(IReadOnlyList<RegionStats> regions) => Names.Select(name =>
	{
		var r = regions.FirstOrDefault(v => v.Name == name);
		var center = regions.FirstOrDefault(v => v.Name == "Center");
		return new Corner(name, r?.RegionOverCenterRg, r?.RegionOverCenterBg, r?.Rg,r?.Bg,center?.Rg,center?.Bg,r?.Rect);
	}).ToArray();

	public Verdict Check(Limits limits)
	{
		var errors = new List<string>();
		void Compare(string field, double? value, double? low, double? high)
		{
			if (value is null)
				errors.Add($"{this.Name} {field} 不可测");
			else if (value < low)
				errors.Add($"{this.Name} {field} {value:G12} < {low:G12}");
			else if (value > high)
				errors.Add($"{this.Name} {field} {value:G12} > {high:G12}");
		}
		Compare("CS_RG", this.Rg, limits.RgMin, limits.RgMax);
		Compare("CS_BG", this.Bg, limits.BgMin, limits.BgMax);
		return new(this.Rg is null || this.Bg is null ? "无效" : errors.Count > 0 ? "FAIL" : "PASS", string.Join("，", errors));
	}
}
