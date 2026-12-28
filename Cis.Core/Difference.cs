namespace Cis.Core;

public sealed record Difference(string Change, Defect Object, string MatchingClusters = "")
{
	public static IEnumerable<Difference> Compare(IReadOnlyList<Defect> before, IReadOnlyList<Defect> after)
	{
		// The stable identity of a line is its axis and index. Match points even when their line membership changed.
		var a = before.Where(d => d.Kind != "cluster").ToDictionary(d => d.Key);
		var b = after.Where(d => d.Kind != "cluster").ToDictionary(d => d.Key);
		var matches = new Dictionary<int, HashSet<int>>();
		var reverse = new Dictionary<int, HashSet<int>>();
		foreach (var (key, item) in a)
		{
			if (!b.TryGetValue(key, out var next))
			{
				yield return new("消失", item);
				continue;
			}
			if (item.Kind == "point" && item.Cluster != 0 && next.Cluster != 0)
			{
				if (!matches.ContainsKey(item.Cluster))
					matches[item.Cluster] = [];
				if (!reverse.ContainsKey(next.Cluster))
					reverse[next.Cluster] = [];
				matches[item.Cluster].Add(next.Cluster);
				reverse[next.Cluster].Add(item.Cluster);
			}
			yield return new(item.Removed == next.Removed ? "仍存在" : next.Removed ? "转为线" : "退出线", next);
		}
		foreach (var (key, item) in b)
		{
			if (!a.ContainsKey(key))
				yield return new("新增", item);
		}
		foreach (var cluster in before.Where(d => d.Kind == "cluster"))
		{
			if (!matches.TryGetValue(cluster.Cluster, out var ids))
				yield return new("消失", cluster);
			else if (ids.Count > 1)
				yield return new("拆分", cluster, string.Join('|', ids));
		}
		foreach (var cluster in after.Where(d => d.Kind == "cluster"))
		{
			if (!reverse.TryGetValue(cluster.Cluster, out var ids))
				yield return new("新增", cluster);
			else
				yield return new(ids.Count > 1 ? "合并" : "仍存在", cluster, string.Join('|', ids));
		}
	}
}
