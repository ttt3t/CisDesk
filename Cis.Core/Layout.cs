using System.Text.Json.Serialization;

namespace Cis.Core;

/// <summary>
/// Physical frame layout. Frame count zero requests strict inference from file length.
/// </summary>
public sealed record Layout
{
	public required string Format { get; init; }
	public required int Width { get; init; }
	public required int Height { get; init; }
	public required int RowStrideBytes { get; init; }
	public long FileHeaderBytes { get; init; }
	public long FileTrailerBytes { get; init; }
	public long FrameGapBytes { get; init; }
	public int FrameCount { get; init; } = 1;
	public required string CfaAtFileOrigin { get; init; }
	public int EffectiveBits
	{
		get => this.Format switch { "RAW8" => 8, "MIPI_RAW10" => 10, "MIPI_RAW12" => 12, _ => field };
		init;
	} = 16;
	public bool BigEndian { get; init; }
	public bool LeftAligned { get; init; }
	public required int WhiteLevelDn { get; init; }
	public int[] BlackLevelDn { get; init; } = [ 0, 0, 0, 0 ];
	public int[]? ActiveRectXYWH { get; init; }

	[JsonIgnore]
	public int Bits => this.Format switch
	{
		"RAW8" => 8, "MIPI_RAW10" => 10, "MIPI_RAW12" => 12, "RAW16" => this.EffectiveBits,
		_ => throw new InvalidDataException("未知 RAW 打包方式"),
	};

	[JsonIgnore]
	public int MinimumStride => checked(this.Width * (this.Format == "RAW16" ? 16 : this.Bits) / 8);

	[JsonIgnore]
	public int PhaseXor => this.CfaAtFileOrigin switch
	{
		"RGGB" => 0, "GRBG" => 1, "GBRG" => 2, "BGGR" => 3,
		_ => throw new InvalidDataException("请确认文件原点的 Bayer 相位"),
	};

	public long FrameStart(int index) =>
		checked(this.FileHeaderBytes + index * ((long)this.RowStrideBytes * this.Height + this.FrameGapBytes));

	public bool Fits(long size)
	{
		var payload = (decimal)size - this.FileHeaderBytes - this.FileTrailerBytes + this.FrameGapBytes;
		var unit = (decimal)this.RowStrideBytes * this.Height + this.FrameGapBytes;
		return payload > 0 && payload % unit == 0 && payload / unit <= 100000 && (this.FrameCount == 0 || payload / unit == this.FrameCount);
	}

	/// <summary>Whole-frame mean and saturation use decoded DN and white level, before CFA, black or ROI processing.</summary>
	public bool SameBrightnessSamples(Layout previous, long size) =>
		this.Format == previous.Format && this.Width == previous.Width && this.Height == previous.Height &&
		this.RowStrideBytes == previous.RowStrideBytes && this.Bits == previous.Bits &&
		this.BigEndian == previous.BigEndian && this.LeftAligned == previous.LeftAligned &&
		this.FileHeaderBytes == previous.FileHeaderBytes && this.FileTrailerBytes == previous.FileTrailerBytes &&
		this.FrameGapBytes == previous.FrameGapBytes && this.WhiteLevelDn == previous.WhiteLevelDn &&
		this.Fits(size) && previous.Fits(size) && this.ResolveFrames(size) == previous.ResolveFrames(size);

	public int ResolveFrames(long size)
	{
		checked
		{
			var frame = (long)this.RowStrideBytes * this.Height;
			var bytes = size - this.FileHeaderBytes - this.FileTrailerBytes + this.FrameGapBytes;
			var span = frame + this.FrameGapBytes;
			var n = this.FrameCount == 0 ? bytes / span : this.FrameCount;
			if (n is <= 0 or > 100000 || bytes != span * n)
				throw new InvalidDataException($"长度不符，文件 {size} B，单帧 {frame} B，差 {bytes - span * n:+0;-0;0} B");
			return (int)n;
		}
	}

	public void Validate()
	{
		if (this.Width is <= 0 or > 65535 || this.Height is <= 0 or > 65535 || (long)this.Width * this.Height > 40000000)
			throw new InvalidDataException("尺寸无效或超过 4000 万像素");
		if (this.FileHeaderBytes < 0 || this.FileTrailerBytes < 0 || this.FrameGapBytes < 0 || this.FrameCount is < 0 or > 100000
			|| this.RowStrideBytes < this.MinimumStride || this.RowStrideBytes > 16777216
			|| (this.Format == "MIPI_RAW10" && this.Width % 4 != 0) || (this.Format == "MIPI_RAW12" && this.Width % 2 != 0))
			throw new InvalidDataException("无效的行跨度、分组宽度、帧数或填充");
		if ((this.Format == "RAW16" && this.Bits is not (10 or 12 or 14 or 16))
			|| this.WhiteLevelDn <= 0 || this.WhiteLevelDn >= 1 << this.Bits || this.BlackLevelDn.Length != 4
			|| this.BlackLevelDn.Any(v => v < 0 || v >= this.WhiteLevelDn))
			throw new InvalidDataException("有效位或黑白电平无效");
		if (this.CfaAtFileOrigin != "UNKNOWN")
			_ = this.PhaseXor;
		if (this.ActiveRectXYWH is not null)
			Area.From(this.ActiveRectXYWH).Inside(new(0, 0, this.Width, this.Height));
	}
}
