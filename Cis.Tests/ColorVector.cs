using Cis.Core;

namespace Cis.Tests;

internal static class ColorVector
{
	internal static readonly Layout Raw = new() { Format = "RAW16", Width = 80, Height = 80, RowStrideBytes = 160,
		EffectiveBits = 10, WhiteLevelDn = 1023, CfaAtFileOrigin = "RGGB", BlackLevelDn = [64,64,64,64] };

	internal static Frame Vector()
	{
		var samples = new ushort[80*80];
		int[][] blocks = [ [376,464,464,340], [344,384,384,300], [342,384,384,296], [338,384,384,294], [340,384,384,295] ];
		var target = new[] {380,464,464,344};
		var rects = Analyzer.ColorAreas(new TestSettings().Resolve(Raw)).Take(5).ToArray();
		var remaining = target.Select(v => v*1600).ToArray();
		for (var y=0; y<80; y++)
		for (var x=0; x<80; x++)
		{
			var block = Array.FindIndex(rects, r => r.Rect.Contains(x,y));
			if (block < 0)
				continue;
			var phase = 2*(y%2)+x%2;
			var v = blocks[block][phase];
			samples[y*80+x] = (ushort)v;
			remaining[phase] -= v;
		}
		var n = new[] {1520,1520,1520,1520};
		for (var i=0; i<samples.Length; ++i)
		{
			if (samples[i] > 0)
				continue;
			var phase = 2*(i/80%2)+i%2;
			var v = remaining[phase]/n[phase];
			samples[i] = (ushort)v;
			remaining[phase] -= v;
			--n[phase];
		}
		return new(80,80,10,samples,Raw);
	}

}
