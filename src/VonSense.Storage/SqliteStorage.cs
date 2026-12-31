using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VonSense.Core.Helpers;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.Storage;

public sealed class SqliteStorage : IAppStorage
{
    private readonly AppPaths _paths;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public SqliteStorage(AppPaths paths)
    {
        _paths = paths;
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default
        };
        _connectionString = builder.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            _paths.EnsureDirectoryExists();

            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);

            await using (var pragmaCmd = conn.CreateCommand())
            {
                pragmaCmd.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON;";
                await pragmaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await ApplyMigrationsAsync(conn, ct).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<string> GetJournalModeAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToString(result, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public async Task<IReadOnlyList<RecentRepoItem>> GetRecentReposAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT path, display_name, last_opened_utc
            FROM recent_repos
            ORDER BY last_opened_utc DESC
            LIMIT 20;
            """;

        var list = new List<RecentRepoItem>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var path = reader.GetString(0);
            var displayName = reader.GetString(1);
            var rawTime = reader.GetString(2);
            var lastOpened = DateTimeOffset.TryParse(
                rawTime,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var dt)
                ? dt
                : DateTimeOffset.UtcNow;

            list.Add(new RecentRepoItem(path, displayName, lastOpened));
        }

        return list;
    }

    public async Task UpsertRecentRepoAsync(string path, string? displayName = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var normalized = Path.GetFullPath(path);
        var name = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileName(normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : displayName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = normalized;
        }

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO recent_repos (path, display_name, last_opened_utc)
            VALUES ($path, $name, $ts)
            ON CONFLICT(path) DO UPDATE SET
                display_name = excluded.display_name,
                last_opened_utc = excluded.last_opened_utc;
            """;
        cmd.Parameters.AddWithValue("$path", normalized);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task RemoveRecentRepoAsync(string path, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var normalized = Path.GetFullPath(path);

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM recent_repos WHERE path = $path;";
        cmd.Parameters.AddWithValue("$path", normalized);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<AppSettings> GetSettingsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM app_settings;";

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            map[reader.GetString(0)] = reader.GetString(1);
        }

        var defaults = AppSettings.Default;

        var theme = map.TryGetValue("theme", out var rawTheme) && Enum.TryParse<AppThemeMode>(rawTheme, out var parsedTheme)
            ? parsedTheme
            : defaults.Theme;

        var fontFamily = map.TryGetValue("code_font_family", out var rawFont) && !string.IsNullOrWhiteSpace(rawFont)
            ? rawFont
            : defaults.CodeFontFamily;

        var fontSize = map.TryGetValue("code_font_size", out var rawSize) &&
                       double.TryParse(rawSize, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSize)
            ? Math.Clamp(parsedSize, 9.0, 28.0)
            : defaults.CodeFontSize;

        var diffLayout = map.TryGetValue("default_diff_layout", out var rawLayout) &&
                         Enum.TryParse<DiffLayoutMode>(rawLayout, out var parsedLayout)
            ? parsedLayout
            : defaults.DefaultDiffLayout;

        var customGit = map.TryGetValue("custom_git_path", out var rawGit)
            ? rawGit
            : defaults.CustomGitPath;

        var diffColors = DiffColorPaletteConfig.DefaultSoft;
        if (map.TryGetValue("diff_color_palette", out var rawPalette) && !string.IsNullOrWhiteSpace(rawPalette))
        {
            try
            {
                diffColors = JsonSerializer.Deserialize(rawPalette, StorageJsonContext.Default.DiffColorPaletteConfig)
                    ?? DiffColorPaletteConfig.DefaultSoft;
            }
            catch
            {
                diffColors = DiffColorPaletteConfig.DefaultSoft;
            }
        }

        var lspSettings = LspSettings.Default;
        if (map.TryGetValue("lsp_settings", out var rawLsp) && !string.IsNullOrWhiteSpace(rawLsp))
        {
            try
            {
                lspSettings = JsonSerializer.Deserialize(rawLsp, StorageJsonContext.Default.LspSettings) ?? LspSettings.Default;
            }
            catch
            {
                lspSettings = LspSettings.Default;
            }
        }

        var language = map.TryGetValue("language", out var rawLang) &&
                       Enum.TryParse<AppLanguageMode>(rawLang, ignoreCase: true, out var parsedLang)
            ? parsedLang
            : defaults.Language;

        var preindex = bool.TryParse(map.GetValueOrDefault("preindex_symbols"), out var enabled) && enabled;
        var preference = map.GetValueOrDefault("windows_gpu_preference") switch
        {
            "default" => WindowsRenderingModePreference.SystemDefault,
            "high_performance" => WindowsRenderingModePreference.HighPerformanceGpu,
            "power_saving" => WindowsRenderingModePreference.PowerSavingGpu,
            "software" => WindowsRenderingModePreference.Software,
            _ => bool.TryParse(map.GetValueOrDefault("windows_hardware_acceleration"), out var hardware) && !hardware
                ? WindowsRenderingModePreference.Software : WindowsRenderingModePreference.SystemDefault
        };
        var previewTabs = map.TryGetValue("use_preview_tabs", out var rawPreview) && bool.TryParse(rawPreview, out var preview)
            ? preview : defaults.UsePreviewTabs;
        return new AppSettings(theme, fontFamily, fontSize, diffLayout, customGit, diffColors, lspSettings, language, preindex, UsePreviewTabs: previewTabs)
        { WindowsGpuPreference = preference };
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        var paletteJson = JsonSerializer.Serialize(settings.EffectiveDiffColors, StorageJsonContext.Default.DiffColorPaletteConfig);
        var lspJson = JsonSerializer.Serialize(settings.EffectiveLsp, StorageJsonContext.Default.LspSettings);
        var pairs = new (string Key, string Value)[]
        {
            ("theme", settings.Theme.ToString()),
            ("code_font_family", settings.CodeFontFamily),
            ("code_font_size", settings.CodeFontSize.ToString(CultureInfo.InvariantCulture)),
            ("default_diff_layout", settings.DefaultDiffLayout.ToString()),
            ("custom_git_path", settings.CustomGitPath),
            ("diff_color_palette", paletteJson),
            ("preindex_symbols", settings.PreindexSymbols.ToString()),
            ("windows_gpu_preference", settings.WindowsGpuPreference switch
            {
                WindowsRenderingModePreference.HighPerformanceGpu => "high_performance",
                WindowsRenderingModePreference.PowerSavingGpu => "power_saving",
                WindowsRenderingModePreference.Software => "software",
                _ => "default"
            }),
            ("windows_hardware_acceleration", settings.WindowsHardwareAcceleration.ToString()),
            ("lsp_settings", lspJson),
            ("language", settings.Language.ToString()),
            ("use_preview_tabs", settings.UsePreviewTabs.ToString())
        };

        foreach (var (key, value) in pairs)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = """
                INSERT INTO app_settings (key, value)
                VALUES ($k, $v)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, bool>> GetFileReviewStatesAsync(
        string repoPath,
        string targetKey,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var normalizedRepo = Path.GetFullPath(repoPath);

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT file_path, is_reviewed
            FROM file_review_states
            WHERE repo_path = $repo AND target_key = $target;
            """;
        cmd.Parameters.AddWithValue("$repo", normalizedRepo);
        cmd.Parameters.AddWithValue("$target", targetKey);

        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result[reader.GetString(0)] = reader.GetInt32(1) != 0;
        }

        return result;
    }

    public async Task SetFileReviewedAsync(
        string repoPath,
        string targetKey,
        string filePath,
        bool isReviewed,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var normalizedRepo = Path.GetFullPath(repoPath);

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO file_review_states (repo_path, target_key, file_path, is_reviewed, updated_utc)
            VALUES ($repo, $target, $file, $rev, $ts)
            ON CONFLICT(repo_path, target_key, file_path) DO UPDATE SET
                is_reviewed = excluded.is_reviewed,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$repo", normalizedRepo);
        cmd.Parameters.AddWithValue("$target", targetKey);
        cmd.Parameters.AddWithValue("$file", filePath);
        cmd.Parameters.AddWithValue("$rev", isReviewed ? 1 : 0);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReviewComment>> GetReviewCommentsAsync(
        string repoPath,
        string targetKey,
        string? filePath = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var normalizedRepo = Path.GetFullPath(repoPath);

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        if (string.IsNullOrEmpty(filePath))
        {
            cmd.CommandText = """
                SELECT id, repo_path, target_key, file_path, start_line, end_line, side, severity, body, created_utc, updated_utc, selection_json
                FROM review_comments
                WHERE repo_path = $repo AND target_key = $target
                ORDER BY file_path ASC, start_line ASC, created_utc ASC;
                """;
        }
        else
        {
            cmd.CommandText = """
                SELECT id, repo_path, target_key, file_path, start_line, end_line, side, severity, body, created_utc, updated_utc, selection_json
                FROM review_comments
                WHERE repo_path = $repo AND target_key = $target AND file_path = $file
                ORDER BY start_line ASC, created_utc ASC;
                """;
            cmd.Parameters.AddWithValue("$file", filePath);
        }

        cmd.Parameters.AddWithValue("$repo", normalizedRepo);
        cmd.Parameters.AddWithValue("$target", targetKey);

        var list = new List<ReviewComment>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var side = Enum.TryParse<DiffSide>(reader.GetString(6), out var parsedSide) ? parsedSide : DiffSide.Right;
            var severity = Enum.TryParse<ReviewSeverity>(reader.GetString(7), out var parsedSev) ? parsedSev : ReviewSeverity.Suggestion;
            var created = DateTimeOffset.TryParse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cDt)
                ? cDt
                : DateTimeOffset.UtcNow;
            var updated = DateTimeOffset.TryParse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var uDt)
                ? uDt
                : DateTimeOffset.UtcNow;

            list.Add(new ReviewComment(
                Id: reader.GetString(0),
                RepoPath: reader.GetString(1),
                TargetKey: reader.GetString(2),
                FilePath: reader.GetString(3),
                StartLine: reader.GetInt32(4),
                EndLine: reader.GetInt32(5),
                Side: side,
                Severity: severity,
                Body: reader.GetString(8),
                CreatedUtc: created,
                UpdatedUtc: updated,
                Selection: reader.IsDBNull(11) ? null : ReadSelection(reader.GetString(11))));
        }

        return list;
    }

    public async Task UpsertReviewCommentAsync(ReviewComment comment, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var normalizedRepo = Path.GetFullPath(comment.RepoPath);

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO review_comments (id, repo_path, target_key, file_path, start_line, end_line, side, severity, body, created_utc, updated_utc, selection_json)
            VALUES ($id, $repo, $target, $file, $start, $end, $side, $sev, $body, $created, $updated, $selection)
            ON CONFLICT(id) DO UPDATE SET
                start_line = excluded.start_line,
                end_line = excluded.end_line,
                side = excluded.side,
                severity = excluded.severity,
                body = excluded.body,
                selection_json = excluded.selection_json,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$id", comment.Id);
        cmd.Parameters.AddWithValue("$repo", normalizedRepo);
        cmd.Parameters.AddWithValue("$target", comment.TargetKey);
        cmd.Parameters.AddWithValue("$file", comment.FilePath);
        cmd.Parameters.AddWithValue("$start", comment.StartLine);
        cmd.Parameters.AddWithValue("$end", comment.EndLine);
        cmd.Parameters.AddWithValue("$side", comment.Side.ToString());
        cmd.Parameters.AddWithValue("$sev", comment.Severity.ToString());
        cmd.Parameters.AddWithValue("$body", comment.Body);
        cmd.Parameters.AddWithValue("$created", comment.CreatedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$updated", comment.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$selection", comment.Selection is null
            ? DBNull.Value
            : JsonSerializer.Serialize(comment.Selection, StorageJsonContext.Default.ReviewTextSelection));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static ReviewTextSelection? ReadSelection(string json)
    {
        try
        {
            var selection = JsonSerializer.Deserialize(json, StorageJsonContext.Default.ReviewTextSelection);
            return selection is { Text.Length: > 0, Spans.Count: > 0 } && selection.Spans.All(s => s is not null)
                ? selection : null;
        }
        catch (JsonException)
        {
            // 选区损坏时仍可读取原有行号和批注正文。
            return null;
        }
    }

    public async Task DeleteReviewCommentAsync(string commentId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM review_comments WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", commentId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var timeoutCmd = conn.CreateCommand();
        timeoutCmd.CommandText = "PRAGMA busy_timeout = 5000;";
        await timeoutCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return conn;
    }

    private static async Task ApplyMigrationsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var currentVersion = await ReadCurrentSchemaVersionAsync(conn, tx: null, ct).ConfigureAwait(false);
        if (currentVersion >= 2)
        {
            return;
        }

        await using var tx = conn.BeginTransaction(IsolationLevel.Serializable, deferred: false);
        await using (var createMigrations = conn.CreateCommand())
        {
            createMigrations.Transaction = tx;
            createMigrations.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    applied_utc TEXT NOT NULL
                );
                """;
            await createMigrations.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        currentVersion = await ReadCurrentSchemaVersionAsync(conn, tx, ct).ConfigureAwait(false);

        if (currentVersion < 1)
        {
            await using var ddl = conn.CreateCommand();
            ddl.Transaction = tx;
            ddl.CommandText = """
                CREATE TABLE IF NOT EXISTS recent_repos (
                    path TEXT PRIMARY KEY,
                    display_name TEXT NOT NULL,
                    last_opened_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS app_settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS file_review_states (
                    repo_path TEXT NOT NULL,
                    target_key TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    is_reviewed INTEGER NOT NULL,
                    updated_utc TEXT NOT NULL,
                    PRIMARY KEY (repo_path, target_key, file_path)
                );

                CREATE TABLE IF NOT EXISTS review_comments (
                    id TEXT PRIMARY KEY,
                    repo_path TEXT NOT NULL,
                    target_key TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    start_line INTEGER NOT NULL,
                    end_line INTEGER NOT NULL,
                    side TEXT NOT NULL,
                    severity TEXT NOT NULL,
                    body TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    selection_json TEXT
                );

                CREATE INDEX IF NOT EXISTS idx_review_comments_lookup
                    ON review_comments (repo_path, target_key, file_path);

                INSERT OR IGNORE INTO schema_migrations (version, applied_utc)
                VALUES (1, $now);
                """;
            ddl.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await ddl.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (currentVersion < 2)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS project_signal_marks (
                    repo_path TEXT NOT NULL,
                    subject_kind INTEGER NOT NULL CHECK(subject_kind IN (1,2,3)),
                    subject_path TEXT NOT NULL COLLATE BINARY,
                    manual_role INTEGER NOT NULL CHECK(manual_role IN (0,1,2)),
                    suppress_auto INTEGER NOT NULL CHECK(suppress_auto IN (0,1)),
                    updated_utc TEXT NOT NULL,
                    PRIMARY KEY(repo_path,subject_kind,subject_path),
                    CHECK(manual_role <> 0 OR suppress_auto = 1),
                    CHECK(subject_kind = 1 OR suppress_auto = 0)
                ) WITHOUT ROWID;
                INSERT OR IGNORE INTO schema_migrations(version,applied_utc) VALUES(2,$now);
                """;
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ReadCurrentSchemaVersionAsync(SqliteConnection conn, SqliteTransaction? tx, CancellationToken ct)
    {
        await using (var existsCmd = conn.CreateCommand())
        {
            existsCmd.Transaction = tx;
            existsCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'schema_migrations';";
            if (await existsCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
            {
                return 0;
            }
        }

        await using var checkCmd = conn.CreateCommand();
        checkCmd.Transaction = tx;
        checkCmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
        var scalar = await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    private const string WindowBoundsSettingKey = "window_bounds";

    private async Task<string?> ReadSettingAsync(string key, CancellationToken ct)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);

        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToString(scalar, CultureInfo.InvariantCulture);
    }

    public async Task<WindowBoundsState?> GetWindowBoundsAsync(CancellationToken ct = default)
    {
        var raw = await ReadSettingAsync(WindowBoundsSettingKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(raw, StorageJsonContext.Default.WindowBoundsState);
        }
        catch
        {
            return null;
        }
    }

    public Task SaveWindowBoundsAsync(WindowBoundsState bounds, CancellationToken ct = default) =>
        WriteSettingAsync(WindowBoundsSettingKey, JsonSerializer.Serialize(bounds, StorageJsonContext.Default.WindowBoundsState), ct);

    private async Task WriteSettingAsync(string key, string value, CancellationToken ct)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_settings (key, value)
            VALUES ($k, $v)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string MarkRepository(string repoPath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));
        return OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
    }

    public async Task<IReadOnlyList<ProjectMark>> GetProjectMarksAsync(string repoPath, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT subject_kind,subject_path,manual_role,suppress_auto FROM project_signal_marks WHERE repo_path=$repo";
        cmd.Parameters.AddWithValue("$repo", MarkRepository(repoPath));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var marks = new List<ProjectMark>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var kind = reader.GetInt32(0) switch { 1 => ProjectMapNodeKind.File, 2 => ProjectMapNodeKind.Directory, _ => ProjectMapNodeKind.Module };
            marks.Add(new(new(kind, reader.GetString(1)), (ManualRole)reader.GetInt32(2), reader.GetBoolean(3)));
        }
        return marks;
    }

    public async Task<ProjectMark?> UpdateProjectMarkAsync(string repoPath, SignalSubject subject,
        ProjectMarkAction action, CancellationToken ct = default)
    {
        if (Path.IsPathRooted(subject.Path) || subject.Path.Contains('\\') || subject.Path.Split('/').Contains(".."))
            throw new ArgumentException(nameof(subject));
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        const string where = " WHERE repo_path=$repo AND subject_kind=$kind AND subject_path=$path";
        cmd.Parameters.AddWithValue("$repo", MarkRepository(repoPath));
        cmd.Parameters.AddWithValue("$kind", subject.Kind switch { ProjectMapNodeKind.File => 1, ProjectMapNodeKind.Directory => 2, _ => 3 });
        cmd.Parameters.AddWithValue("$path", subject.Path);
        cmd.CommandText = "SELECT manual_role,suppress_auto FROM project_signal_marks" + where;
        var role = ManualRole.None;
        bool suppress = false;
        await using (var row = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await row.ReadAsync(ct).ConfigureAwait(false))
            {
                role = (ManualRole)row.GetInt32(0);
                suppress = row.GetBoolean(1);
            }
        }
        switch (action)
        {
            case ProjectMarkAction.SetBusiness: role = ManualRole.Business; break;
            case ProjectMarkAction.SetKey: role = ManualRole.Key; break;
            case ProjectMarkAction.ClearManual: role = ManualRole.None; break;
            case ProjectMarkAction.Suppress when subject.Kind == ProjectMapNodeKind.File: suppress = true; break;
            case ProjectMarkAction.Restore: suppress = false; break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
        var remove = role == ManualRole.None && !suppress;
        cmd.CommandText = remove ? "DELETE FROM project_signal_marks" + where : """
            INSERT INTO project_signal_marks VALUES($repo,$kind,$path,$role,$suppress,$now)
            ON CONFLICT(repo_path,subject_kind,subject_path) DO UPDATE SET
                manual_role=excluded.manual_role,suppress_auto=excluded.suppress_auto,updated_utc=excluded.updated_utc
            """;
        cmd.Parameters.AddWithValue("$role", (int)role);
        cmd.Parameters.AddWithValue("$suppress", suppress);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return remove ? null : new(subject, role, suppress);
    }

    private const string ProjectDrawerWidthKey = "project_drawer_width";

    public async Task<double> GetProjectDrawerWidthAsync(CancellationToken ct = default)
    {
        var raw = await ReadSettingAsync(ProjectDrawerWidthKey, ct).ConfigureAwait(false);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var width)
            ? WindowBoundsHelper.NormalizeProjectDrawerWidth(width)
            : WindowBoundsHelper.DefaultProjectDrawerWidth;
    }

    public Task SaveProjectDrawerWidthAsync(double width, CancellationToken ct = default) =>
        WriteSettingAsync(ProjectDrawerWidthKey,
            WindowBoundsHelper.NormalizeProjectDrawerWidth(width).ToString(CultureInfo.InvariantCulture), ct);
}
