using Dapper;
using Starward.Features.Database;
using Starward.Platforms.Custom;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Starward.Features.Platforms;

/// <summary>
/// SQLite-backed store for user-added custom local PC games.
/// Uses an independent CREATE TABLE IF NOT EXISTS table so upstream DatabaseService USER_VERSION stays untouched.
/// </summary>
public sealed class SqliteCustomGameStore : ICustomGameStore
{
    private const string EnsureTableSql = """
        CREATE TABLE IF NOT EXISTS CustomGameEntry
        (
            Id                  TEXT NOT NULL PRIMARY KEY,
            Name                TEXT NOT NULL,
            ExePath             TEXT NOT NULL,
            LaunchArguments     TEXT,
            WorkingDirectory    TEXT,
            IconPath            TEXT,
            BackgroundPath      TEXT,
            ScreenshotDirectory TEXT,
            CreatedAt           TEXT NOT NULL
        );
        """;

    private static bool _tableInitialized;
    private static readonly object _initLock = new();

    private static void EnsureTable()
    {
        if (_tableInitialized)
        {
            return;
        }
        lock (_initLock)
        {
            if (_tableInitialized)
            {
                return;
            }
            using var con = DatabaseService.CreateConnection();
            con.Execute(EnsureTableSql);
            _tableInitialized = true;
        }
    }

    public IReadOnlyList<CustomGameRecord> GetAll()
    {
        try
        {
            EnsureTable();
            using var con = DatabaseService.CreateConnection();
            return con.Query<CustomGameRecord>("SELECT * FROM CustomGameEntry ORDER BY CreatedAt ASC;").ToList();
        }
        catch
        {
            return [];
        }
    }

    public CustomGameRecord? GetById(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }
        try
        {
            EnsureTable();
            using var con = DatabaseService.CreateConnection();
            return con.QuerySingleOrDefault<CustomGameRecord>("SELECT * FROM CustomGameEntry WHERE Id = @id;", new { id });
        }
        catch
        {
            return null;
        }
    }

    public void Upsert(CustomGameRecord record)
    {
        EnsureTable();
        using var con = DatabaseService.CreateConnection();
        con.Execute("""
            INSERT INTO CustomGameEntry (Id, Name, ExePath, LaunchArguments, WorkingDirectory, IconPath, BackgroundPath, ScreenshotDirectory, CreatedAt)
            VALUES (@Id, @Name, @ExePath, @LaunchArguments, @WorkingDirectory, @IconPath, @BackgroundPath, @ScreenshotDirectory, @CreatedAt)
            ON CONFLICT(Id) DO UPDATE SET
                Name                = excluded.Name,
                ExePath             = excluded.ExePath,
                LaunchArguments     = excluded.LaunchArguments,
                WorkingDirectory    = excluded.WorkingDirectory,
                IconPath            = excluded.IconPath,
                BackgroundPath      = excluded.BackgroundPath,
                ScreenshotDirectory = excluded.ScreenshotDirectory;
            """, record);
    }

    public void Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }
        EnsureTable();
        using var con = DatabaseService.CreateConnection();
        con.Execute("DELETE FROM CustomGameEntry WHERE Id = @id;", new { id });
    }
}
