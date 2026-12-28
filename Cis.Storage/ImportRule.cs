using Cis.Core;
using System.Text.RegularExpressions;

namespace Cis.Storage;

/// <summary>
/// A project-specific rule explicitly saved by the operator. All space-separated tokens must match.
/// </summary>
public sealed record ImportRule(string Token, Recipe Plan, bool Automatic = false)
{
	public bool Matches(string name) => !string.IsNullOrWhiteSpace(this.Token) && this.Token.Split(' ', StringSplitOptions.RemoveEmptyEntries)
		.All(t => Regex.IsMatch(name, @"(?<![\p{L}\p{N}])" + Regex.Escape(t) + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
}
