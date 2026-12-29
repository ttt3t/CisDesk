namespace Cis.Core;

/// <summary>Source DN in fixed order R, Gr, Gb, B.</summary>
public sealed record BlackSetting(string Source = "layout", int[]? Dn = null)
{
	public int[] Resolve(Layout layout)
	{
		var levels = this.Dn ?? layout.BlackLevelDn;
		if (levels.Any(v => v >= layout.WhiteLevelDn))
			throw new InvalidDataException($"黑电平必须小于本文件白电平 {layout.WhiteLevelDn} DN");
		return levels;
	}

	public void Validate()
	{
		if (this.Source == "layout" && this.Dn is null)
			return;
		if (this.Source != "override" || this.Dn is not { Length: 4 } || this.Dn.Any(d => d is < 0 or >= 65535))
			throw new InvalidDataException("请选择跟随文件或填写四个非负整数 R、Gr、Gb、B");
	}
}
