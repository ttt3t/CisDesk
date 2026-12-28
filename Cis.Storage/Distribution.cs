namespace Cis.Storage;

/// <summary>
/// Facet counts using all conditions except the facet's own filter.
/// </summary>
public sealed class Distribution
{
	public Dictionary<string, Dictionary<string, int>> Groups { get; } = [];
	public int Total { get; internal set; }
	public int Below { get; internal set; }
	public int Within { get; internal set; }
	public int Above { get; internal set; }
	public int Missing { get; internal set; }
}
