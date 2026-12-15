using Microsoft.EntityFrameworkCore;
using System;
using System.IO;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.Core.Database;

public class SongSearchMapDbContext : DbContext
{
    public DbSet<SongSearchMap> SongSearchMaps => Set<SongSearchMap>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        var directory = AppDataPaths.LyricsDirectory;
        Directory.CreateDirectory(directory);
        optionsBuilder.UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "song_maps.db")
        }.ConnectionString);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // 为原始元数据字段建立复合唯一索引，保障高频查询效率
        modelBuilder.Entity<SongSearchMap>()
            .HasIndex(s => new { s.OriginalTitle, s.OriginalArtist, s.OriginalAlbum })
            .IsUnique();
    }

    private static readonly SemaphoreSlim SchemaGate = new(1, 1);

    internal void EnsureSchema(CancellationToken cancellationToken = default)
    {
        // Diagnostics and playback can open an empty database concurrently.
        SchemaGate.Wait(cancellationToken);
        try { Database.EnsureCreated(); }
        finally { SchemaGate.Release(); }
    }

    public static void InitializeDatabase()
    {
        try
        {
            using var context = new SongSearchMapDbContext();
            context.EnsureSchema();
        }
        catch
        {
            // Ignore database initialization failures to prevent app crashing on startup.
        }
    }
}
