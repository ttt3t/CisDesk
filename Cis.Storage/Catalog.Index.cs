using Cis.Core;
using Dapper;
using System.Text.Json;

namespace Cis.Storage;

public sealed partial class Catalog
{
	public void Assign(IEnumerable<long> ids, Layout? layout, string? scene)
	{
		layout?.Validate();
		var template = layout is null ? null : JsonSerializer.Serialize(layout, Recipe.Json);
		this.Write((db, tx) => db.Execute("UPDATE Asset SET Template=@template,Scene=@scene WHERE Id=@id AND Type='RAW'",
			ids.Select(id => new { id, template, scene }), tx));
	}

	public void Index(string root, bool recursive, IEnumerable<SourceEntry> files, Action<int>? progress, CancellationToken ct)
	{
		// A scan stamp is published only for the files actually visited. Interrupted scans never mark unseen files offline.
		var seen = DateTime.UtcNow.Ticks;
		long rootId = 0;
		this.Write((db, tx) =>
		{
			rootId = db.ExecuteScalar<long>("""
				INSERT INTO SourceRoot(Path,Recursive) VALUES(@root,@recursive)
				ON CONFLICT(Path) DO UPDATE SET Recursive=max(Recursive,excluded.Recursive) RETURNING Id
				""", new { root, recursive }, tx);
		});
		var count = 0;
		foreach (var group in files.Chunk(200))
		{
			ct.ThrowIfCancellationRequested();
			this.Write((db, tx) =>
			{
				foreach (var f in group)
				{
					var old = db.QuerySingleOrDefault<(long Id, long Bytes, long Stamp, string Issue)>("""
						SELECT a.Id,v.Bytes,v.Stamp,a.Issue FROM Asset a JOIN SourceRevision v ON v.Id=a.Revision
						WHERE RootId=@rootId AND RelativePath=@RelativePath
						""", new { rootId, f.RelativePath }, tx);
					var id = old.Id;
					if (id == 0)
					{
						id = db.ExecuteScalar<long>("""
							INSERT INTO Asset(RootId,RelativePath,Type,Meta) VALUES(@rootId,@RelativePath,@Type,@Meta) RETURNING Id
							""", new { rootId, f.RelativePath, f.Type, f.Meta }, tx);
					}
					if (old.Id == 0 || old.Bytes != f.Bytes || old.Stamp != f.Stamp || old.Issue == "源已变化")
					{
						var revision = db.ExecuteScalar<long>("""
							INSERT INTO SourceRevision(AssetId,Bytes,Stamp) VALUES(@id,@Bytes,@Stamp) RETURNING Id
							""", new { id, f.Bytes, f.Stamp }, tx);
						db.Execute("UPDATE Asset SET Revision=@revision WHERE Id=@id", new { id, revision }, tx);
					}
					db.Execute("UPDATE Asset SET Seen=@seen,Issue=@Issue WHERE Id=@id", new { id, seen, f.Issue }, tx);
				}
			});
			count += group.Length;
			progress?.Invoke(count);
		}
		ct.ThrowIfCancellationRequested();
		if (recursive)
			this.Write((db, tx) => db.Execute("UPDATE Asset SET Issue='源离线' WHERE RootId=@rootId AND Seen<>@seen", new { rootId, seen }, tx));
	}

	public void Offline(long rootId) => this.Write((db, tx) =>
		db.Execute("UPDATE Asset SET Issue='源离线' WHERE RootId=@rootId", new { rootId }, tx));

	public void Relocate(long rootId, string folder, IReadOnlyDictionary<long, long> verifiedStamps)
	{
		this.Write((db, tx) =>
		{
			db.Execute("UPDATE SourceRoot SET Path=@folder WHERE Id=@rootId", new { folder, rootId }, tx);
			db.Execute("UPDATE Asset SET Issue='源已变化' WHERE RootId=@rootId", new { rootId }, tx);
			foreach (var (id, stamp) in verifiedStamps)
			{
				db.Execute("UPDATE Asset SET Issue='' WHERE Id=@id AND RootId=@rootId", new { id, rootId }, tx);
				db.Execute("UPDATE SourceRevision SET Stamp=@stamp WHERE Id=(SELECT Revision FROM Asset WHERE Id=@id AND RootId=@rootId)",
					new { id, rootId, stamp }, tx);
			}
		});
	}

	public IReadOnlyList<(long Id, string Path, bool Recursive)> Roots()
	{
		using var db = this.Open();
		return db.Query<(long, string, bool)>("SELECT Id, Path, Recursive FROM SourceRoot ORDER BY Id").ToArray();
	}

	public void UpdateMetadata(IEnumerable<(long Id, string Meta, string? Scene)> changes) =>
		this.Write((db, tx) => db.Execute("UPDATE Asset SET Meta=@Meta, Scene=coalesce(Scene,@Scene) WHERE Id=@Id",
			changes.Select(v => new { v.Id, v.Meta, v.Scene }), tx));
}
