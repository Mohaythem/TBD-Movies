using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace TBDMovies.Infrastructure.Persistence.Migrations;

public class DatabaseMigrator
{
    public const int LatestVersion = 33;
    private readonly string _connectionString;

    public DatabaseMigrator(string connectionString)
    {
        _connectionString = connectionString;
    }

    private static readonly IReadOnlyList<string> MigrationScripts = new[]
    {
        // 0001_initial
        @"
            CREATE TABLE movies (
                id INTEGER PRIMARY KEY,
                provider TEXT NOT NULL,
                external_id TEXT NOT NULL,
                title TEXT NOT NULL,
                original_title TEXT,
                year INTEGER,
                overview TEXT,
                runtime_minutes INTEGER,
                rating REAL,
                poster_path TEXT,
                date_added TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE(provider, external_id)
            );

            CREATE TABLE media_files (
                id INTEGER PRIMARY KEY,
                movie_id INTEGER REFERENCES movies(id) ON DELETE SET NULL,
                current_path TEXT NOT NULL,
                path_key TEXT NOT NULL UNIQUE,
                file_size INTEGER NOT NULL CHECK(file_size >= 0),
                extension TEXT,
                resolution TEXT,
                codec TEXT,
                source TEXT,
                status TEXT NOT NULL DEFAULT 'PRESENT' CHECK(status IN ('PRESENT', 'MISSING')),
                discovered_at TEXT NOT NULL,
                last_seen_at TEXT NOT NULL
            );

            CREATE TABLE metadata_cache (
                id INTEGER PRIMARY KEY,
                provider TEXT NOT NULL,
                cache_key TEXT NOT NULL,
                payload TEXT NOT NULL,
                fetched_at TEXT NOT NULL,
                expires_at TEXT,
                UNIQUE(provider, cache_key)
            );

            CREATE TABLE file_operations (
                id TEXT PRIMARY KEY,
                operation_type TEXT NOT NULL CHECK(operation_type IN ('MOVE', 'RENAME')),
                source_path TEXT NOT NULL,
                destination_path TEXT NOT NULL,
                state TEXT NOT NULL CHECK(state IN (
                    'PLANNED', 'VALIDATED', 'EXECUTING', 'FS_VERIFIED',
                    'COMMITTED', 'FAILED', 'RECOVERY_REQUIRED'
                )),
                media_file_id INTEGER REFERENCES media_files(id) ON DELETE SET NULL,
                reverses_operation_id TEXT REFERENCES file_operations(id) ON DELETE SET NULL,
                source_size INTEGER,
                source_mtime_ns INTEGER,
                source_dev TEXT,
                source_ino TEXT,
                destination_size INTEGER,
                destination_mtime_ns INTEGER,
                destination_dev TEXT,
                destination_ino TEXT,
                destination_sha256 TEXT,
                strategy TEXT,
                error_code TEXT,
                error_message TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE INDEX idx_file_operations_state ON file_operations(state);
            CREATE INDEX idx_file_operations_media_file_id ON file_operations(media_file_id);

            CREATE TABLE watched_folders (
                id INTEGER PRIMARY KEY,
                path TEXT NOT NULL COLLATE NOCASE UNIQUE,
                folder_role TEXT NOT NULL CHECK(folder_role IN ('MOVIES', 'SCAN')),
                enabled INTEGER NOT NULL DEFAULT 1 CHECK(enabled IN (0, 1)),
                created_at TEXT NOT NULL
            );

            CREATE TABLE settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
        ",
        // 0002_portable_filesystem_identity
        @"
            PRAGMA defer_foreign_keys = ON;

            CREATE TABLE file_operations_portable (
                id TEXT PRIMARY KEY,
                operation_type TEXT NOT NULL CHECK(operation_type IN ('MOVE', 'RENAME')),
                source_path TEXT NOT NULL,
                destination_path TEXT NOT NULL,
                state TEXT NOT NULL CHECK(state IN (
                    'PLANNED', 'VALIDATED', 'EXECUTING', 'FS_VERIFIED',
                    'COMMITTED', 'FAILED', 'RECOVERY_REQUIRED'
                )),
                media_file_id INTEGER REFERENCES media_files(id) ON DELETE SET NULL,
                reverses_operation_id TEXT REFERENCES file_operations_portable(id) ON DELETE SET NULL,
                source_size INTEGER,
                source_mtime_ns INTEGER,
                source_dev TEXT,
                source_ino TEXT,
                destination_size INTEGER,
                destination_mtime_ns INTEGER,
                destination_dev TEXT,
                destination_ino TEXT,
                destination_sha256 TEXT,
                strategy TEXT,
                error_code TEXT,
                error_message TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            INSERT INTO file_operations_portable (
                id, operation_type, source_path, destination_path, state,
                media_file_id, reverses_operation_id,
                source_size, source_mtime_ns, source_dev, source_ino,
                destination_size, destination_mtime_ns, destination_dev, destination_ino,
                destination_sha256, strategy, error_code, error_message, created_at, updated_at
            )
            SELECT
                id, operation_type, source_path, destination_path, state,
                media_file_id, reverses_operation_id,
                source_size, source_mtime_ns, CAST(source_dev AS TEXT), CAST(source_ino AS TEXT),
                destination_size, destination_mtime_ns,
                CAST(destination_dev AS TEXT), CAST(destination_ino AS TEXT),
                destination_sha256, strategy, error_code, error_message, created_at, updated_at
            FROM file_operations;

            DROP TABLE file_operations;
            ALTER TABLE file_operations_portable RENAME TO file_operations;

            CREATE INDEX idx_file_operations_state ON file_operations(state);
            CREATE INDEX idx_file_operations_media_file_id ON file_operations(media_file_id);
        ",
        // 0003_movie_catalog
        @"
            ALTER TABLE movies ADD COLUMN genres TEXT NOT NULL DEFAULT '[]';
            CREATE INDEX idx_media_files_movie_id ON media_files(movie_id);
        ",
        // 0004_personal_library_foundation
        @"
            CREATE TABLE movie_personal_state (
                movie_id INTEGER PRIMARY KEY REFERENCES movies(id) ON DELETE CASCADE,
                preference TEXT NOT NULL DEFAULT 'NO_OPINION'
                    CHECK(preference IN ('NO_OPINION', 'LIKED', 'BLACKLISTED')),
                watchlist_added_at TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE INDEX idx_movie_personal_state_preference ON movie_personal_state(preference);
            CREATE INDEX idx_movie_personal_state_watchlist ON movie_personal_state(watchlist_added_at);

            CREATE TABLE watch_events (
                id INTEGER PRIMARY KEY,
                movie_id INTEGER NOT NULL REFERENCES movies(id) ON DELETE CASCADE,
                watched_at TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE INDEX idx_watch_events_movie_watched ON watch_events(movie_id, watched_at, id);
        ",
        // 0005_offline_movie_registration
        @"
            PRAGMA defer_foreign_keys = ON;

            CREATE TABLE movies_offline_registration (
                id INTEGER PRIMARY KEY,
                provider TEXT,
                external_id TEXT,
                title TEXT NOT NULL,
                original_title TEXT,
                year INTEGER,
                overview TEXT,
                runtime_minutes INTEGER,
                rating REAL,
                poster_path TEXT,
                date_added TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                genres TEXT NOT NULL DEFAULT '[]',
                metadata_status TEXT NOT NULL DEFAULT 'PENDING'
                    CHECK(metadata_status IN ('PENDING', 'READY', 'FAILED', 'NEEDS_MATCH')),
                CHECK (
                    (provider IS NULL AND external_id IS NULL)
                    OR (
                        provider IS NOT NULL
                        AND external_id IS NOT NULL
                        AND length(trim(provider)) > 0
                        AND length(trim(external_id)) > 0
                    )
                ),
                CHECK (
                    metadata_status != 'READY'
                    OR (provider IS NOT NULL AND external_id IS NOT NULL)
                ),
                UNIQUE(provider, external_id)
            );

            INSERT INTO movies_offline_registration (
                id, provider, external_id, title, original_title, year, overview,
                runtime_minutes, rating, poster_path, date_added, created_at, updated_at,
                genres, metadata_status
            )
            SELECT
                id, provider, external_id, title, original_title, year, overview,
                runtime_minutes, rating, poster_path, date_added, created_at, updated_at,
                genres, 'READY'
            FROM movies;

            DROP TABLE movies;
            ALTER TABLE movies_offline_registration RENAME TO movies;
        ",
        // 0006_tv_hierarchy
        //
        // The TV catalog: show -> season -> episode, plus the link from an episode to the media files
        // already registered in media_files. Additive only - no existing table is rewritten, so an
        // existing movie library migrates by gaining empty tables.
        //
        // Identity is the row id everywhere. sort_title is the normalized title registration matches on
        // (see TvShowCatalogData.NormalizeTitle) and is unique, so scanning the same show twice reuses
        // one show row instead of creating a second. The pair uniqueness on (show_id, season_number) and
        // (season_id, episode_number) is what keeps a repeated scan idempotent.
        //
        // episode_media_files has the media file as its primary key: one file belongs to at most one
        // episode, while an episode can carry several files (a 1080p and a 4K copy of the same episode).
        // Deleting a media file removes the link and leaves the episode registered; that is the same
        // rule the movie side follows for a missing file.
        @"
            CREATE TABLE tv_shows (
                id INTEGER PRIMARY KEY,
                provider TEXT,
                external_id TEXT,
                title TEXT NOT NULL,
                sort_title TEXT NOT NULL,
                original_title TEXT,
                year INTEGER,
                overview TEXT,
                genres TEXT NOT NULL DEFAULT '[]',
                poster_path TEXT,
                metadata_status TEXT NOT NULL DEFAULT 'PENDING'
                    CHECK(metadata_status IN ('PENDING', 'READY', 'FAILED', 'NEEDS_MATCH')),
                date_added TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                CHECK (length(trim(title)) > 0),
                CHECK (length(trim(sort_title)) > 0),
                CHECK (year IS NULL OR (year >= 1 AND year <= 9999)),
                CHECK (
                    (provider IS NULL AND external_id IS NULL)
                    OR (
                        provider IS NOT NULL
                        AND external_id IS NOT NULL
                        AND length(trim(provider)) > 0
                        AND length(trim(external_id)) > 0
                    )
                ),
                CHECK (
                    metadata_status != 'READY'
                    OR (provider IS NOT NULL AND external_id IS NOT NULL)
                ),
                UNIQUE(provider, external_id)
            );

            CREATE UNIQUE INDEX idx_tv_shows_sort_title ON tv_shows(sort_title);

            CREATE TABLE tv_seasons (
                id INTEGER PRIMARY KEY,
                show_id INTEGER NOT NULL REFERENCES tv_shows(id) ON DELETE CASCADE,
                season_number INTEGER NOT NULL CHECK(season_number >= 0 AND season_number <= 999),
                title TEXT,
                overview TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE(show_id, season_number)
            );

            CREATE INDEX idx_tv_seasons_show_id ON tv_seasons(show_id);

            CREATE TABLE tv_episodes (
                id INTEGER PRIMARY KEY,
                season_id INTEGER NOT NULL REFERENCES tv_seasons(id) ON DELETE CASCADE,
                episode_number INTEGER NOT NULL CHECK(episode_number >= 0 AND episode_number <= 999),
                title TEXT,
                overview TEXT,
                runtime_minutes INTEGER CHECK(runtime_minutes IS NULL OR runtime_minutes > 0),
                air_date TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE(season_id, episode_number)
            );

            CREATE INDEX idx_tv_episodes_season_id ON tv_episodes(season_id);

            CREATE TABLE episode_media_files (
                media_file_id INTEGER PRIMARY KEY REFERENCES media_files(id) ON DELETE CASCADE,
                episode_id INTEGER NOT NULL REFERENCES tv_episodes(id) ON DELETE CASCADE,
                linked_at TEXT NOT NULL
            );

            CREATE INDEX idx_episode_media_files_episode_id ON episode_media_files(episode_id);
        ",
        // 0007_media_details_enrichment
        @"
            ALTER TABLE movies ADD COLUMN backdrop_path TEXT;
            ALTER TABLE movies ADD COLUMN tagline TEXT;

            ALTER TABLE tv_shows ADD COLUMN backdrop_path TEXT;
            ALTER TABLE tv_shows ADD COLUMN rating REAL;
            ALTER TABLE tv_shows ADD COLUMN tagline TEXT;

            ALTER TABLE tv_seasons ADD COLUMN poster_path TEXT;
            ALTER TABLE tv_seasons ADD COLUMN air_date TEXT;
            ALTER TABLE tv_seasons ADD COLUMN external_id TEXT;

            ALTER TABLE tv_episodes ADD COLUMN still_path TEXT;
            ALTER TABLE tv_episodes ADD COLUMN rating REAL;
            ALTER TABLE tv_episodes ADD COLUMN external_id TEXT;
        ",
        // 0008_durable_watch_history
        @"
            PRAGMA defer_foreign_keys = ON;
            CREATE TABLE watch_events_new (
                id INTEGER PRIMARY KEY,
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'EPISODE')),
                movie_id INTEGER REFERENCES movies(id) ON DELETE SET NULL,
                episode_id INTEGER REFERENCES tv_episodes(id) ON DELETE SET NULL,
                watched_at TEXT NOT NULL,
                created_at TEXT NOT NULL,
                title_snapshot TEXT NOT NULL,
                year_snapshot INTEGER,
                show_title_snapshot TEXT,
                season_number_snapshot INTEGER,
                episode_number_snapshot INTEGER,
                artwork_reference TEXT,
                backdrop_reference TEXT,
                poster_reference TEXT,
                CHECK (
                    (media_kind = 'MOVIE' AND episode_id IS NULL) OR
                    (media_kind = 'EPISODE' AND movie_id IS NULL)
                )
            );
            INSERT INTO watch_events_new
                (id, media_kind, movie_id, watched_at, created_at, title_snapshot, year_snapshot,
                 artwork_reference, poster_reference)
            SELECT w.id, 'MOVIE', w.movie_id, w.watched_at, w.created_at, m.title, m.year,
                   COALESCE(m.backdrop_path, m.poster_path), m.poster_path
              FROM watch_events w JOIN movies m ON m.id = w.movie_id;
            DROP TABLE watch_events;
            ALTER TABLE watch_events_new RENAME TO watch_events;
            CREATE INDEX idx_watch_events_movie_watched ON watch_events(movie_id, julianday(watched_at), id);
            CREATE INDEX idx_watch_events_episode_watched ON watch_events(episode_id, julianday(watched_at), id);
            CREATE INDEX idx_watch_events_recent ON watch_events(julianday(watched_at) DESC, id DESC);
        ",
        // 0009_reconcile_watch_events_artwork_columns
        // Corrective migration for schema drift: some databases reached user_version = 8 under an
        // earlier revision of the 0008 script that did NOT create the backdrop_reference and
        // poster_reference columns. Because the migrator never re-runs a version it has already
        // stamped, those installs are permanently stuck on the old watch_events shape, and every
        // write (Mark Watched) fails with 'table watch_events has no column named poster_reference'.
        // Rebuild both shapes, preserving artwork columns when present and using NULL only when a
        // historical v8 database lacks those columns. GetMigrationScript resolves the projection.
        @"
            PRAGMA defer_foreign_keys = ON;
            CREATE TABLE watch_events_reconciled (
                id INTEGER PRIMARY KEY,
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'EPISODE')),
                movie_id INTEGER REFERENCES movies(id) ON DELETE SET NULL,
                episode_id INTEGER REFERENCES tv_episodes(id) ON DELETE SET NULL,
                watched_at TEXT NOT NULL,
                created_at TEXT NOT NULL,
                title_snapshot TEXT NOT NULL,
                year_snapshot INTEGER,
                show_title_snapshot TEXT,
                season_number_snapshot INTEGER,
                episode_number_snapshot INTEGER,
                artwork_reference TEXT,
                backdrop_reference TEXT,
                poster_reference TEXT,
                CHECK (
                    (media_kind = 'MOVIE' AND episode_id IS NULL) OR
                    (media_kind = 'EPISODE' AND movie_id IS NULL)
                )
            );
            INSERT INTO watch_events_reconciled
                (id, media_kind, movie_id, episode_id, watched_at, created_at, title_snapshot,
                 year_snapshot, show_title_snapshot, season_number_snapshot, episode_number_snapshot,
                 artwork_reference, backdrop_reference, poster_reference)
            SELECT id, media_kind, movie_id, episode_id, watched_at, created_at, title_snapshot,
                   year_snapshot, show_title_snapshot, season_number_snapshot, episode_number_snapshot,
                   artwork_reference, __V8_BACKDROP__, __V8_POSTER__
              FROM watch_events;
            DROP TABLE watch_events;
            ALTER TABLE watch_events_reconciled RENAME TO watch_events;
            CREATE INDEX idx_watch_events_movie_watched ON watch_events(movie_id, julianday(watched_at), id);
            CREATE INDEX idx_watch_events_episode_watched ON watch_events(episode_id, julianday(watched_at), id);
            CREATE INDEX idx_watch_events_recent ON watch_events(julianday(watched_at) DESC, id DESC);
        ",
        // 0010_tv_show_import_aliases
        // Stable local TV import identity. Episode import resolves a show by its filename-derived
        // sort_title; metadata matching later overwrites title/sort_title with the provider's canonical
        // values, so a later episode arriving under the original filename alias could no longer find the
        // show and created a duplicate (and could then collide on tv_shows UNIQUE(provider, external_id)
        // when matched). This table keeps the immutable local import aliases independent of display
        // metadata. Existing shows are backfilled with their current sort_title so present resolvability
        // survives the next metadata change; aliases already lost to an earlier overwrite cannot be
        // recovered but no future import will split a show again.
        @"
            CREATE TABLE tv_show_aliases (
                id INTEGER PRIMARY KEY,
                show_id INTEGER NOT NULL REFERENCES tv_shows(id) ON DELETE CASCADE,
                alias_sort_title TEXT NOT NULL,
                created_at TEXT NOT NULL,
                UNIQUE(alias_sort_title)
            );
            CREATE INDEX idx_tv_show_aliases_show_id ON tv_show_aliases(show_id);
            INSERT INTO tv_show_aliases (show_id, alias_sort_title, created_at)
            SELECT id, sort_title, created_at FROM tv_shows;
        ",
        // 0011_custom_list_membership
        // Makes the already-exposed custom list real: a movie can belong to a custom list. The list is
        // identified by its stable slot key (the settings-stored custom list), not a catalog row, so
        // renaming the list keeps its membership. A movie deleted from the catalog cascades out of every
        // list; deleting a custom list removes only its rows here. Watchlist and Favorites are unchanged
        // (they remain movie_personal_state).
        @"
            CREATE TABLE custom_list_movies (
                id INTEGER PRIMARY KEY,
                list_key TEXT NOT NULL,
                movie_id INTEGER NOT NULL REFERENCES movies(id) ON DELETE CASCADE,
                added_at TEXT NOT NULL,
                UNIQUE(list_key, movie_id)
            );
            CREATE INDEX idx_custom_list_movies_list ON custom_list_movies(list_key);
        ",
        // 0012_custom_list_definitions
        // Promote custom lists from a single fixed settings slot to real, independently identified lists.
        // Before this migration a custom list was only a display name in the UI settings row
        // 'ui_custom_lists', and all membership shared one fixed key ('thrillers') in custom_list_movies,
        // so only one list could ever hold movies. This migration makes each list a row in custom_lists
        // with a stable id, and rekeys membership on that id in custom_list_members. The list name becomes
        // display-only (a rename never changes identity or loses membership), and a movie can belong to
        // any number of lists.
        //
        // Data preservation runs inside the same transaction as the backup-protected forward migration:
        //   1. Every name stored in 'ui_custom_lists' (a JSON array in the settings table, which lives in
        //      this same database) becomes one custom_lists row, in array order. Malformed settings JSON is
        //      ignored (json_valid guard) so a bad settings value degrades to "no import" instead of failing
        //      the migration.
        //   2. If the previous single-slot membership had rows but no name was stored, one 'My List' row is
        //      created so those movies are not lost.
        //   3. The old fixed-slot ('thrillers') membership is moved onto the first list, preserving added_at.
        // The obsolete custom_list_movies table is then dropped. The settings row is left untouched; the UI
        // no longer reads it.
        @"
            PRAGMA defer_foreign_keys = ON;

            CREATE TABLE custom_lists (
                id INTEGER PRIMARY KEY,
                display_name TEXT NOT NULL,
                created_at TEXT NOT NULL,
                CHECK (length(trim(display_name)) > 0)
            );
            CREATE INDEX idx_custom_lists_created ON custom_lists(created_at, id);

            CREATE TABLE custom_list_members (
                id INTEGER PRIMARY KEY,
                list_id INTEGER NOT NULL REFERENCES custom_lists(id) ON DELETE CASCADE,
                movie_id INTEGER NOT NULL REFERENCES movies(id) ON DELETE CASCADE,
                added_at TEXT NOT NULL,
                UNIQUE(list_id, movie_id)
            );
            CREATE INDEX idx_custom_list_members_list ON custom_list_members(list_id);
            CREATE INDEX idx_custom_list_members_movie ON custom_list_members(movie_id);

            INSERT INTO custom_lists (display_name, created_at)
            SELECT trim(je.value), strftime('%Y-%m-%dT%H:%M:%fZ','now')
              FROM settings s, json_each(s.value) je
             WHERE s.key = 'ui_custom_lists'
               AND json_valid(s.value)
               AND json_type(s.value) = 'array'
               AND je.type = 'text'
               AND length(trim(je.value)) > 0
             ORDER BY je.id;

            INSERT INTO custom_lists (display_name, created_at)
            SELECT 'My List', strftime('%Y-%m-%dT%H:%M:%fZ','now')
             WHERE EXISTS (SELECT 1 FROM custom_list_movies)
               AND NOT EXISTS (SELECT 1 FROM custom_lists);

            INSERT INTO custom_list_members (list_id, movie_id, added_at)
            SELECT (SELECT id FROM custom_lists ORDER BY id LIMIT 1), clm.movie_id, clm.added_at
              FROM custom_list_movies clm
             WHERE EXISTS (SELECT 1 FROM custom_lists);

            DROP TABLE custom_list_movies;
        ",
        // 0013_custom_list_mixed_media
        // Lets a custom list hold TV shows as well as movies. v12's custom_list_members kept a NOT NULL
        // movie_id; this rebuilds it so a member is a movie OR a show, tagged by media_kind, with the two
        // foreign keys mutually exclusive (a CHECK enforces exactly one). Existing v12 movie memberships
        // are copied forward unchanged as MOVIE rows, preserving their ids and added_at. Per-kind
        // uniqueness is enforced by two partial unique indexes (a plain UNIQUE over nullable columns would
        // treat NULLs as distinct and let a show be added twice). Deleting a movie or a show still cascades
        // its membership rows; deleting a list still cascades all of its rows.
        @"
            PRAGMA defer_foreign_keys = ON;

            CREATE TABLE custom_list_members_mixed (
                id INTEGER PRIMARY KEY,
                list_id INTEGER NOT NULL REFERENCES custom_lists(id) ON DELETE CASCADE,
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'SHOW')),
                movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
                show_id INTEGER REFERENCES tv_shows(id) ON DELETE CASCADE,
                added_at TEXT NOT NULL,
                CHECK (
                    (media_kind = 'MOVIE' AND movie_id IS NOT NULL AND show_id IS NULL)
                    OR (media_kind = 'SHOW' AND show_id IS NOT NULL AND movie_id IS NULL)
                )
            );

            INSERT INTO custom_list_members_mixed (id, list_id, media_kind, movie_id, show_id, added_at)
            SELECT id, list_id, 'MOVIE', movie_id, NULL, added_at FROM custom_list_members;

            DROP TABLE custom_list_members;
            ALTER TABLE custom_list_members_mixed RENAME TO custom_list_members;

            CREATE INDEX idx_custom_list_members_list ON custom_list_members(list_id);
            CREATE INDEX idx_custom_list_members_movie ON custom_list_members(movie_id);
            CREATE INDEX idx_custom_list_members_show ON custom_list_members(show_id);
            CREATE UNIQUE INDEX ux_custom_list_members_movie
                ON custom_list_members(list_id, movie_id) WHERE movie_id IS NOT NULL;
            CREATE UNIQUE INDEX ux_custom_list_members_show
                ON custom_list_members(list_id, show_id) WHERE show_id IS NOT NULL;
        ",
        // v14: a persisted "review match recommended" flag. A movie can carry confident metadata yet still
        // want a human glance (e.g. it was auto-picked from a close popularity tie-break). Additive column,
        // default 0; no table rebuild, so the metadata_status CHECK is untouched.
        @"
            ALTER TABLE movies ADD COLUMN review_match INTEGER NOT NULL DEFAULT 0;
        ",
        // v15: persist the last time a movie or show was opened in the UI. Additive nullable columns;
        // existing date-added and metadata timestamps are unchanged.
        @"
            ALTER TABLE movies ADD COLUMN last_opened_at TEXT NULL;
            ALTER TABLE tv_shows ADD COLUMN last_opened_at TEXT NULL;
        ",
        // v16: one current viewing row per logical movie or episode. Historical watch_events remain append-only.
        @"
            CREATE TABLE active_viewings (
                id INTEGER PRIMARY KEY,
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'EPISODE')),
                movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
                episode_id INTEGER REFERENCES tv_episodes(id) ON DELETE CASCADE,
                media_file_id INTEGER REFERENCES media_files(id) ON DELETE SET NULL,
                title_snapshot TEXT NOT NULL,
                year_snapshot INTEGER,
                season_number_snapshot INTEGER,
                episode_number_snapshot INTEGER,
                episode_title_snapshot TEXT,
                path TEXT NOT NULL,
                started_at TEXT NOT NULL,
                artwork_reference TEXT,
                backdrop_reference TEXT,
                poster_reference TEXT,
                CHECK ((media_kind = 'MOVIE' AND movie_id IS NOT NULL AND episode_id IS NULL)
                    OR (media_kind = 'EPISODE' AND episode_id IS NOT NULL AND movie_id IS NULL))
            );
            CREATE UNIQUE INDEX ux_active_viewings_movie ON active_viewings(movie_id) WHERE movie_id IS NOT NULL;
            CREATE UNIQUE INDEX ux_active_viewings_episode ON active_viewings(episode_id) WHERE episode_id IS NOT NULL;
            CREATE INDEX idx_active_viewings_started ON active_viewings(julianday(started_at) DESC, id DESC);
        ",
        // v17: persist independent TV-show Favorites and Watch Later membership.
        @"
            CREATE TABLE tv_show_personal_state (
                show_id INTEGER PRIMARY KEY REFERENCES tv_shows(id) ON DELETE CASCADE,
                is_favorite INTEGER NOT NULL DEFAULT 0 CHECK(is_favorite IN (0, 1)),
                watch_later_added_at TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX idx_tv_show_personal_state_favorite ON tv_show_personal_state(is_favorite);
            CREATE INDEX idx_tv_show_personal_state_watch_later ON tv_show_personal_state(watch_later_added_at);
        ",
        // v18: account-scoped complete Trakt resources. No local catalog or watch-state relations.
        @"
            CREATE TABLE trakt_resource_cache (
                account_id TEXT NOT NULL,
                resource_key TEXT NOT NULL,
                payload_json TEXT,
                succeeded_at TEXT,
                attempted_at TEXT NOT NULL,
                error_code TEXT,
                PRIMARY KEY (account_id, resource_key),
                CHECK (length(trim(account_id)) > 0),
                CHECK (length(trim(resource_key)) > 0),
                CHECK (length(trim(attempted_at)) > 0),
                CHECK (payload_json IS NULL OR json_valid(payload_json) = 1)
            );
            CREATE INDEX idx_trakt_resource_cache_account ON trakt_resource_cache(account_id);
        ",
        // v19: custom display title overrides for movies and TV shows.
        @"
            ALTER TABLE movies ADD COLUMN custom_display_title TEXT NULL;
            ALTER TABLE tv_shows ADD COLUMN custom_display_title TEXT NULL;
        ",
        // v20: scale & sorting indexes for catalog queries.
        @"
            CREATE INDEX IF NOT EXISTS idx_movies_date_added ON movies(date_added DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_movies_last_opened ON movies(last_opened_at DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_movies_title ON movies(title COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS idx_tv_shows_date_added ON tv_shows(date_added DESC, id DESC);
        ",
        // v21: local playback progress tracking for resume functionality.
        @"
            CREATE TABLE playback_progress (
                media_file_id INTEGER PRIMARY KEY REFERENCES media_files(id) ON DELETE CASCADE,
                position_seconds REAL NOT NULL CHECK(position_seconds >= 0),
                total_duration_seconds REAL NULL CHECK(total_duration_seconds IS NULL OR total_duration_seconds > 0),
                last_watched_at TEXT NOT NULL
            );
            CREATE INDEX idx_playback_progress_watched ON playback_progress(julianday(last_watched_at) DESC);
        ",
        // v22: unified Trakt custom lists, cloud media support, and offline actions queue.
        @"
            ALTER TABLE custom_lists ADD COLUMN trakt_list_id INTEGER DEFAULT NULL;
            ALTER TABLE custom_lists ADD COLUMN trakt_slug TEXT DEFAULT NULL;
            ALTER TABLE custom_lists ADD COLUMN sync_status TEXT NOT NULL DEFAULT 'SYNCED';
            ALTER TABLE custom_lists ADD COLUMN is_deleted INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE custom_lists ADD COLUMN last_synced_at TEXT DEFAULT NULL;
            CREATE INDEX idx_custom_lists_trakt ON custom_lists(trakt_list_id);

            CREATE TABLE custom_list_members_new (
                id INTEGER PRIMARY KEY,
                list_id INTEGER NOT NULL REFERENCES custom_lists(id) ON DELETE CASCADE,
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'SHOW')),
                tmdb_id INTEGER DEFAULT NULL,
                movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
                show_id INTEGER REFERENCES tv_shows(id) ON DELETE CASCADE,
                cloud_title TEXT NULL,
                cloud_year INTEGER NULL,
                added_at TEXT NOT NULL,
                CHECK (
                    (media_kind IN ('MOVIE', 'SHOW')) AND
                    (
                        (media_kind = 'MOVIE' AND movie_id IS NOT NULL AND show_id IS NULL) OR
                        (media_kind = 'SHOW' AND show_id IS NOT NULL AND movie_id IS NULL) OR
                        (movie_id IS NULL AND show_id IS NULL AND tmdb_id IS NOT NULL AND tmdb_id > 0)
                    )
                )
            );

            INSERT INTO custom_list_members_new (id, list_id, media_kind, tmdb_id, movie_id, show_id, cloud_title, cloud_year, added_at)
            SELECT clm.id, clm.list_id, clm.media_kind,
                   CASE 
                       WHEN clm.media_kind = 'MOVIE' AND m.provider = 'tmdb' AND m.external_id GLOB '[0-9]*' 
                           THEN CAST(m.external_id AS INTEGER)
                       WHEN clm.media_kind = 'SHOW' AND s.provider = 'tmdb' AND s.external_id GLOB '[0-9]*' 
                           THEN CAST(s.external_id AS INTEGER)
                       ELSE NULL 
                   END,
                   clm.movie_id, clm.show_id, NULL, NULL, clm.added_at
              FROM custom_list_members clm
              LEFT JOIN movies m ON m.id = clm.movie_id
              LEFT JOIN tv_shows s ON s.id = clm.show_id;

            DROP TABLE custom_list_members;
            ALTER TABLE custom_list_members_new RENAME TO custom_list_members;

            CREATE INDEX idx_custom_list_members_list ON custom_list_members(list_id);
            CREATE INDEX idx_custom_list_members_movie ON custom_list_members(movie_id);
            CREATE INDEX idx_custom_list_members_show ON custom_list_members(show_id);
            CREATE UNIQUE INDEX ux_custom_list_members_movie 
                ON custom_list_members(list_id, movie_id) WHERE movie_id IS NOT NULL;
            CREATE UNIQUE INDEX ux_custom_list_members_show 
                ON custom_list_members(list_id, show_id) WHERE show_id IS NOT NULL;
            CREATE UNIQUE INDEX ux_custom_list_members_tmdb 
                ON custom_list_members(list_id, media_kind, tmdb_id) WHERE tmdb_id IS NOT NULL;

            CREATE TABLE custom_list_pending_actions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                list_id INTEGER NOT NULL REFERENCES custom_lists(id) ON DELETE CASCADE,
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'SHOW')),
                tmdb_id INTEGER NOT NULL CHECK(tmdb_id > 0),
                action_type TEXT NOT NULL CHECK(action_type IN ('ADD', 'REMOVE')),
                created_at TEXT NOT NULL
            );
            CREATE INDEX idx_pending_actions_list ON custom_list_pending_actions(list_id);
        ",

        // 0023_relax_custom_list_pending_actions_for_create_list
        @"
            CREATE TABLE custom_list_pending_actions_new (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                list_id INTEGER NOT NULL REFERENCES custom_lists(id) ON DELETE CASCADE,
                media_kind TEXT CHECK(media_kind IS NULL OR media_kind IN ('MOVIE', 'SHOW')),
                tmdb_id INTEGER CHECK(tmdb_id IS NULL OR tmdb_id > 0),
                action_type TEXT NOT NULL CHECK(action_type IN ('ADD', 'REMOVE', 'CREATE_LIST')),
                created_at TEXT NOT NULL
            );

            INSERT INTO custom_list_pending_actions_new (id, list_id, media_kind, tmdb_id, action_type, created_at)
            SELECT id, list_id, media_kind, tmdb_id, action_type, created_at
              FROM custom_list_pending_actions;

            DROP TABLE custom_list_pending_actions;
            ALTER TABLE custom_list_pending_actions_new RENAME TO custom_list_pending_actions;
            CREATE INDEX idx_pending_actions_list ON custom_list_pending_actions(list_id);
        ",

        // 0024_trakt_pending_watched_and_watchlist_actions
        @"
            CREATE TABLE trakt_pending_watched_actions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'EPISODE')),
                tmdb_id INTEGER NOT NULL CHECK(tmdb_id > 0),
                season_number INTEGER CHECK(season_number IS NULL OR season_number >= 0),
                episode_number INTEGER CHECK(episode_number IS NULL OR episode_number > 0),
                watched_at TEXT NOT NULL,
                is_watched INTEGER NOT NULL CHECK(is_watched IN (0, 1)),
                created_at TEXT NOT NULL
            );
            CREATE INDEX idx_trakt_pending_watched ON trakt_pending_watched_actions(media_kind, tmdb_id);

            CREATE TABLE trakt_pending_watchlist_actions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'SHOW')),
                tmdb_id INTEGER NOT NULL CHECK(tmdb_id > 0),
                action TEXT NOT NULL CHECK(action IN ('ADD', 'REMOVE')),
                created_at TEXT NOT NULL
            );
            CREATE INDEX idx_trakt_pending_watchlist ON trakt_pending_watchlist_actions(media_kind, tmdb_id);
        ",
        // Migration 25: Drop playback_progress table
        """
            DROP TABLE IF EXISTS playback_progress;
        """,
        // Migration 26: Cloud-only flag for movies and TV shows
        """
            ALTER TABLE movies ADD COLUMN is_cloud_only INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE tv_shows ADD COLUMN is_cloud_only INTEGER NOT NULL DEFAULT 0;
            CREATE INDEX IF NOT EXISTS idx_movies_cloud_only ON movies(is_cloud_only);
            CREATE INDEX IF NOT EXISTS idx_tv_shows_cloud_only ON tv_shows(is_cloud_only);
        """,
        // Migration 27: Scale performance indexes for 10,000+ media libraries
        """
            CREATE INDEX IF NOT EXISTS idx_watch_events_media_kind_episode ON watch_events(media_kind, episode_id, julianday(watched_at) DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_watch_events_media_kind_movie ON watch_events(media_kind, movie_id, julianday(watched_at) DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_movies_provider_ext ON movies(provider COLLATE NOCASE, external_id);
            CREATE INDEX IF NOT EXISTS idx_tv_shows_provider_ext ON tv_shows(provider COLLATE NOCASE, external_id);
            CREATE INDEX IF NOT EXISTS idx_media_files_movie_status ON media_files(movie_id, status);
            CREATE INDEX IF NOT EXISTS idx_episode_media_files_file_id ON episode_media_files(media_file_id, episode_id);
        """,
        // Migration 28: Allow 'SHOW' in trakt_pending_watched_actions
        """
            CREATE TABLE trakt_pending_watched_actions_new (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'EPISODE', 'SHOW')),
                tmdb_id INTEGER NOT NULL CHECK(tmdb_id > 0),
                season_number INTEGER CHECK(season_number IS NULL OR season_number >= 0),
                episode_number INTEGER CHECK(episode_number IS NULL OR episode_number > 0),
                watched_at TEXT NOT NULL,
                is_watched INTEGER NOT NULL CHECK(is_watched IN (0, 1)),
                created_at TEXT NOT NULL
            );
            INSERT INTO trakt_pending_watched_actions_new (id, media_kind, tmdb_id, season_number, episode_number, watched_at, is_watched, created_at)
            SELECT id, media_kind, tmdb_id, season_number, episode_number, watched_at, is_watched, created_at
            FROM trakt_pending_watched_actions;
            DROP TABLE trakt_pending_watched_actions;
            ALTER TABLE trakt_pending_watched_actions_new RENAME TO trakt_pending_watched_actions;
            CREATE INDEX idx_trakt_pending_watched ON trakt_pending_watched_actions(media_kind, tmdb_id);
        """,
        // Migration 29: Movie collection columns
        """
            ALTER TABLE movies ADD COLUMN collection_id INTEGER;
            ALTER TABLE movies ADD COLUMN collection_name TEXT;
        """,
        // Migration 30: Personal 1-10 ratings and Trakt pending rating queue
        """
            CREATE TABLE personal_ratings (
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'SHOW', 'EPISODE')),
                media_id INTEGER NOT NULL CHECK(media_id > 0),
                rating INTEGER NOT NULL CHECK(rating BETWEEN 1 AND 10),
                rated_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (media_kind, media_id)
            );
            CREATE TABLE trakt_pending_rating_actions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                media_kind TEXT NOT NULL CHECK(media_kind IN ('MOVIE', 'SHOW', 'EPISODE')),
                tmdb_id INTEGER NOT NULL CHECK(tmdb_id > 0),
                season_number INTEGER CHECK(season_number IS NULL OR season_number >= 0),
                episode_number INTEGER CHECK(episode_number IS NULL OR episode_number > 0),
                rating INTEGER CHECK(rating IS NULL OR (rating BETWEEN 1 AND 10)),
                rated_at TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE INDEX idx_trakt_pending_ratings ON trakt_pending_rating_actions(media_kind, tmdb_id);
        """,

        // Migration 31: Restore playback_progress for local & cross-device resume position
        """
            CREATE TABLE IF NOT EXISTS playback_progress (
                media_file_id INTEGER PRIMARY KEY REFERENCES media_files(id) ON DELETE CASCADE,
                position_seconds REAL NOT NULL CHECK(position_seconds >= 0),
                total_duration_seconds REAL,
                last_watched_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_playback_progress_watched ON playback_progress(julianday(last_watched_at) DESC);
        """,

        // Migration 32: Local bilingual metadata cache (EN + AR) for instant offline language switching
        """
            CREATE TABLE IF NOT EXISTS localized_metadata (
                entity_type TEXT NOT NULL CHECK(entity_type IN ('movie', 'show', 'season', 'episode')),
                entity_id INTEGER NOT NULL,
                lang TEXT NOT NULL CHECK(lang IN ('en', 'ar')),
                original_language TEXT NULL,
                title TEXT NULL,
                overview TEXT NULL,
                tagline TEXT NULL,
                collection_name TEXT NULL,
                PRIMARY KEY(entity_type, entity_id, lang)
            );
        """,

        // 0033_hot_query_indexes
        """
            CREATE INDEX IF NOT EXISTS idx_tv_episodes_air_date ON tv_episodes(air_date);
            CREATE INDEX IF NOT EXISTS idx_media_files_status ON media_files(status);
            CREATE INDEX IF NOT EXISTS idx_file_operations_created_id ON file_operations(created_at DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_localized_metadata_type_lang_entity ON localized_metadata(entity_type, lang, entity_id);
        """
    };

    public void Migrate(int targetVersion = LatestVersion)
    {
        if (targetVersion < 0 || targetVersion > MigrationScripts.Count)
            throw new ArgumentOutOfRangeException(nameof(targetVersion));

        using var writeGate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        // Read and reject the version before changing any connection or database pragmas. A version-0
        // database with user tables is an unknown schema, not a new TBDMovies database; adopting it would
        // make an unsupported database look successfully migrated.
        var currentVersion = ReadIntPragma(connection, "user_version");
        if (currentVersion < 0)
            throw new InvalidOperationException($"Database schema version {currentVersion} is invalid.");
        if (currentVersion > MigrationScripts.Count)
            throw new InvalidOperationException($"Database schema version {currentVersion} is newer than this build.");
        if (targetVersion < currentVersion)
            throw new InvalidOperationException(
                $"Cannot migrate schema version {currentVersion} down to target version {targetVersion}; downgrades are not supported.");
        if (currentVersion == 0 && HasUserSchemaObjects(connection))
            throw new InvalidOperationException("A non-empty database with schema version 0 is not a supported TBDMovies schema.");

        ExecutePragma(connection, "foreign_keys", "ON");
        ExecutePragma(connection, "journal_mode", "WAL");
        ExecutePragma(connection, "synchronous", "NORMAL");
        ExecutePragma(connection, "secure_delete", "ON");
        ExecutePragma(connection, "busy_timeout", "10000");

        // Fast path: when the database is already at the target latest version, skip redundant
        // PRAGMA foreign_key_check and exhaustive schema validation (column introspection),
        // verifying table and index existence before returning.
        if (currentVersion == LatestVersion && targetVersion == LatestVersion)
        {
            ValidateSchema(connection, exhaustive: false);
            // Audit 2026-12-31 27-14: sweep pre-existing polymorphic
            // orphans even on the already-current fast path — that is
            // exactly where long-lived databases sit.
            SweepPolymorphicOrphans(connection);
            return;
        }

        EnsureForeignKeyIntegrity(connection, null, "Existing database");

        // Protect an existing database before a forward migration. A brand-new database (version 0) has
        // no data to protect, so no backup is taken. If the required backup cannot be created or
        // verified, this throws and no migration runs: the database is left untouched (fail closed).
        string? verifiedBackupPath = null;
        if (currentVersion > 0 && currentVersion < targetVersion)
        {
            verifiedBackupPath = DatabaseSafetyBackup.CreateVerifiedBackup(
                connection, _connectionString, currentVersion, $"migrate-to-v{targetVersion}",
                pruneOldBackups: false);
        }

        for (var i = currentVersion; i < targetVersion; i++)
        {
            var requiresForeignKeysOff = i is 4 or 7 or 8 or 21 or 22;
            if (requiresForeignKeysOff) ExecutePragma(connection, "foreign_keys", "OFF");
            try
            {
                using var tx = connection.BeginTransaction(deferred: false);
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = GetMigrationScript(i, connection, tx);
                cmd.ExecuteNonQuery();

                // Validate the complete current schema while the final migration is still rollbackable.
                // This prevents a bad final schema from being stamped as successfully migrated.
                // Keep the v14 validation gate before its commit as well as validating v15.
                // Adding a migration must not weaken the prior rollback boundary on a corrupt schema.
                if (i + 1 >= 14 && targetVersion == LatestVersion)
                    ValidateSchema(connection, tx, includeActivity: i + 1 >= 15,
                        includeViewing: i + 1 >= 16, includeShowPersonal: i + 1 >= 17,
                        includeTrakt: i + 1 >= 18, includeCustomTitle: i + 1 >= 19,
                        includeScaleIndexes: i + 1 >= 20, includePlaybackProgress: (i + 1 >= 21 && i + 1 < 25) || i + 1 >= 31,
                        includeUnifiedTraktLists: i + 1 >= 22,
                        includeRelaxedPendingActions: i + 1 >= 23,
                        includeTraktPendingActions: i + 1 >= 24,
                        includeCloudOnly: i + 1 >= 26,
                        includePerfIndexes: i + 1 >= 27,
                        includeCollections: i + 1 >= 29,
                        includeRatings: i + 1 >= 30,
                        includeLocalizedMetadata: i + 1 >= 32,
                        includeHotQueryIndexes: i + 1 >= 33);

                cmd.CommandText = $"PRAGMA user_version = {i + 1};";
                cmd.ExecuteNonQuery();
                EnsureForeignKeyIntegrity(connection, tx, $"Migration {i + 1}");
                tx.Commit();
            }
            finally
            {
                if (requiresForeignKeysOff)
                {
                    ExecutePragma(connection, "foreign_keys", "ON");
                    if (ReadIntPragma(connection, "foreign_keys") != 1)
                        throw new InvalidOperationException("Foreign-key enforcement was not restored after migration.");
                }
            }
        }

        if (targetVersion == LatestVersion) ValidateSchema(connection);
        // Audit 2026-12-31 27-14: see SweepPolymorphicOrphans.
        SweepPolymorphicOrphans(connection);
        if (verifiedBackupPath is not null)
            DatabaseSafetyBackup.PruneAfterSuccessfulMigration(verifiedBackupPath);
    }

/// <summary>
    /// Audit 2026-12-31 27-14: personal_ratings (v30) and localized_metadata
    /// (v32) key rows polymorphically by catalog id with no foreign key.
    /// Entity deletes now remove their rows in the same transaction
    /// (PolymorphicEntityCleanup), but orphans created before that fix — or
    /// by any path that deleted a parent with foreign_keys off — were never
    /// swept. Catalog ids are plain INTEGER PRIMARY KEYs, so SQLite can
    /// reuse a deleted max-row id and an orphan rating would reattach to a
    /// different title (and sync to Trakt under its TMDB id).
    ///
    /// This idempotent anti-join sweep runs on every Migrate (no schema
    /// bump) in one transaction and deletes only rows whose parent
    /// definitively does not exist: known kind/type values only, and a
    /// statement is skipped entirely unless the child and every parent
    /// table it references exist (pre-v30/v32 or minimal schemas). Rows
    /// with unknown kind/type values are left alone. All other child
    /// tables have real FKs (cascades + EnsureForeignKeyIntegrity), so
    /// these two are the only same-shape tables.
    /// </summary>
    private static void SweepPolymorphicOrphans(SqliteConnection connection)
    {
        var sweepRatings = TableExists(connection, "personal_ratings")
            && TableExists(connection, "movies")
            && TableExists(connection, "tv_shows")
            && TableExists(connection, "tv_episodes");
        var sweepLocalized = TableExists(connection, "localized_metadata")
            && TableExists(connection, "movies")
            && TableExists(connection, "tv_shows")
            && TableExists(connection, "tv_seasons")
            && TableExists(connection, "tv_episodes");
        if (!sweepRatings && !sweepLocalized)
        {
            return;
        }

        using var tx = connection.BeginTransaction(deferred: false);
        if (sweepRatings)
        {
            ExecuteSweep(connection, tx, """
                DELETE FROM personal_ratings
                 WHERE (media_kind = 'MOVIE'
                        AND NOT EXISTS (SELECT 1 FROM movies WHERE movies.id = personal_ratings.media_id))
                    OR (media_kind = 'SHOW'
                        AND NOT EXISTS (SELECT 1 FROM tv_shows WHERE tv_shows.id = personal_ratings.media_id))
                    OR (media_kind = 'EPISODE'
                        AND NOT EXISTS (SELECT 1 FROM tv_episodes WHERE tv_episodes.id = personal_ratings.media_id));
                """);
        }

        if (sweepLocalized)
        {
            ExecuteSweep(connection, tx, """
                DELETE FROM localized_metadata
                 WHERE (entity_type = 'movie'
                        AND NOT EXISTS (SELECT 1 FROM movies WHERE movies.id = localized_metadata.entity_id))
                    OR (entity_type = 'show'
                        AND NOT EXISTS (SELECT 1 FROM tv_shows WHERE tv_shows.id = localized_metadata.entity_id))
                    OR (entity_type = 'season'
                        AND NOT EXISTS (SELECT 1 FROM tv_seasons WHERE tv_seasons.id = localized_metadata.entity_id))
                    OR (entity_type = 'episode'
                        AND NOT EXISTS (SELECT 1 FROM tv_episodes WHERE tv_episodes.id = localized_metadata.entity_id));
                """);
        }

        tx.Commit();
    }

    private static bool TableExists(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", table);
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    private static void ExecuteSweep(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void ValidateSchema(SqliteConnection connection, SqliteTransaction? transaction = null,
        bool includeActivity = true, bool includeViewing = true, bool includeShowPersonal = true,
        bool includeTrakt = true, bool includeCustomTitle = true, bool includeScaleIndexes = true,
        bool includePlaybackProgress = true, bool includeUnifiedTraktLists = true,
        bool includeRelaxedPendingActions = true, bool includeTraktPendingActions = true,
        bool includeCloudOnly = true, bool includePerfIndexes = true, bool includeCollections = true, bool includeRatings = true, bool includeLocalizedMetadata = true, bool includeHotQueryIndexes = true, bool exhaustive = true)
    {
        var requiredTables = new[]
        {
            "movies", "media_files", "metadata_cache", "file_operations", "watched_folders",
            "settings", "movie_personal_state", "watch_events",
            "tv_shows", "tv_seasons", "tv_episodes", "episode_media_files", "tv_show_aliases",
            "custom_lists", "custom_list_members"
        };
        var requiredIndexes = new[]
        {
            "idx_file_operations_state", "idx_file_operations_media_file_id", "idx_media_files_movie_id",
            "idx_movie_personal_state_preference", "idx_movie_personal_state_watchlist",
            "idx_watch_events_movie_watched", "idx_watch_events_episode_watched", "idx_watch_events_recent",
            "idx_tv_shows_sort_title", "idx_tv_seasons_show_id", "idx_tv_episodes_season_id",
            "idx_episode_media_files_episode_id", "idx_tv_show_aliases_show_id",
            "idx_custom_lists_created", "idx_custom_list_members_list", "idx_custom_list_members_movie",
            "idx_custom_list_members_show", "ux_custom_list_members_movie", "ux_custom_list_members_show"
        };
        foreach (var table in requiredTables) RequireSchemaObject(connection, "table", table, transaction);
        foreach (var index in requiredIndexes) RequireSchemaObject(connection, "index", index, transaction);
        if (includeViewing)
        {
            RequireSchemaObject(connection, "table", "active_viewings", transaction);
            foreach (var index in new[] { "ux_active_viewings_movie", "ux_active_viewings_episode", "idx_active_viewings_started" })
                RequireSchemaObject(connection, "index", index, transaction);
        if (exhaustive)
            {
                RequireTableColumns(connection, "active_viewings", transaction,
                    "media_kind", "movie_id", "episode_id", "media_file_id", "path", "started_at");
            }
        }
        if (includeShowPersonal)
        {
            RequireSchemaObject(connection, "table", "tv_show_personal_state", transaction);
            foreach (var index in new[] { "idx_tv_show_personal_state_favorite", "idx_tv_show_personal_state_watch_later" })
                RequireSchemaObject(connection, "index", index, transaction);
        if (exhaustive)
            {
                RequireTableColumns(connection, "tv_show_personal_state", transaction,
                    "show_id", "is_favorite", "watch_later_added_at", "created_at", "updated_at");
            }
        }
        if (includeTrakt)
        {
            RequireSchemaObject(connection, "table", "trakt_resource_cache", transaction);
            RequireSchemaObject(connection, "index", "idx_trakt_resource_cache_account", transaction);
        if (exhaustive)
            {
                RequireTableColumns(connection, "trakt_resource_cache", transaction,
                    "account_id", "resource_key", "payload_json", "succeeded_at", "attempted_at", "error_code");
            }
        }
        if (includeScaleIndexes)
        {
            foreach (var index in new[] { "idx_movies_date_added", "idx_movies_last_opened", "idx_movies_title", "idx_tv_shows_date_added" })
                RequireSchemaObject(connection, "index", index, transaction);
        }
        if (includePerfIndexes)
        {
            foreach (var index in new[]
            {
                "idx_watch_events_media_kind_episode",
                "idx_watch_events_media_kind_movie",
                "idx_movies_provider_ext",
                "idx_tv_shows_provider_ext",
                "idx_media_files_movie_status",
                "idx_episode_media_files_file_id"
            })
                RequireSchemaObject(connection, "index", index, transaction);
        }
        if (includePlaybackProgress)
        {
            RequireSchemaObject(connection, "table", "playback_progress", transaction);
            RequireSchemaObject(connection, "index", "idx_playback_progress_watched", transaction);
        if (exhaustive)
            {
                RequireTableColumns(connection, "playback_progress", transaction,
                    "media_file_id", "position_seconds", "total_duration_seconds", "last_watched_at");
            }
        }
        if (includeLocalizedMetadata)
        {
            RequireSchemaObject(connection, "table", "localized_metadata", transaction);
            if (exhaustive)
            {
                RequireTableColumns(connection, "localized_metadata", transaction,
                    "entity_type", "entity_id", "lang", "original_language", "title", "overview", "tagline", "collection_name");
            }
        }
        if (includeHotQueryIndexes)
        {
            foreach (var index in new[]
            {
                "idx_tv_episodes_air_date",
                "idx_media_files_status",
                "idx_file_operations_created_id",
                "idx_localized_metadata_type_lang_entity"
            })
                RequireSchemaObject(connection, "index", index, transaction);
        }
        if (includeUnifiedTraktLists)
        {
            RequireSchemaObject(connection, "table", "custom_list_pending_actions", transaction);
            RequireSchemaObject(connection, "index", "idx_pending_actions_list", transaction);
            RequireSchemaObject(connection, "index", "idx_custom_lists_trakt", transaction);
            RequireSchemaObject(connection, "index", "ux_custom_list_members_tmdb", transaction);
        if (exhaustive)
            {
                RequireTableColumns(connection, "custom_lists", transaction,
                    "trakt_list_id", "trakt_slug", "sync_status", "is_deleted", "last_synced_at");
                RequireTableColumns(connection, "custom_list_members", transaction, "tmdb_id", "cloud_title", "cloud_year");
                RequireTableColumns(connection, "custom_list_pending_actions", transaction,
                    "list_id", "media_kind", "tmdb_id", "action_type", "created_at");
                if (includeRelaxedPendingActions)
                {
                    RequireColumnNullable(connection, "custom_list_pending_actions", "media_kind", transaction);
                    RequireColumnNullable(connection, "custom_list_pending_actions", "tmdb_id", transaction);
                }
            }
        }
        if (includeTraktPendingActions)
        {
            RequireSchemaObject(connection, "table", "trakt_pending_watched_actions", transaction);
            RequireSchemaObject(connection, "table", "trakt_pending_watchlist_actions", transaction);
            RequireSchemaObject(connection, "index", "idx_trakt_pending_watched", transaction);
            RequireSchemaObject(connection, "index", "idx_trakt_pending_watchlist", transaction);
        if (exhaustive)
            {
                RequireTableColumns(connection, "trakt_pending_watched_actions", transaction,
                    "media_kind", "tmdb_id", "season_number", "episode_number", "watched_at", "is_watched", "created_at");
                RequireTableColumns(connection, "trakt_pending_watchlist_actions", transaction,
                    "media_kind", "tmdb_id", "action", "created_at");
            }
        }
        if (includeRatings)
        {
            RequireSchemaObject(connection, "table", "personal_ratings", transaction);
            RequireSchemaObject(connection, "table", "trakt_pending_rating_actions", transaction);
            RequireSchemaObject(connection, "index", "idx_trakt_pending_ratings", transaction);
        }
        if (exhaustive)
        {
            // Column-level guard: user_version alone cannot detect a table left on an older shape by a
            // migration script that was edited after it had already been stamped (the drift that made
            // Mark Watched fail with 'no column named poster_reference'). Assert the columns the write
            // paths depend on actually exist so any future drift fails startup loudly instead of being
            // masked behind a generic runtime error dialog.
            RequireTableColumns(connection, "watch_events", transaction,
                "artwork_reference", "backdrop_reference", "poster_reference");
            RequireTableColumns(connection, "movies", transaction, "review_match");
            if (includeActivity)
            {
                RequireTableColumns(connection, "movies", transaction, "last_opened_at");
                RequireTableColumns(connection, "tv_shows", transaction, "last_opened_at");
            }
            if (includeCustomTitle)
            {
                RequireTableColumns(connection, "movies", transaction, "custom_display_title");
                RequireTableColumns(connection, "tv_shows", transaction, "custom_display_title");
            }
            if (includeCloudOnly)
            {
                RequireSchemaObject(connection, "index", "idx_movies_cloud_only", transaction);
                RequireSchemaObject(connection, "index", "idx_tv_shows_cloud_only", transaction);
                RequireTableColumns(connection, "movies", transaction, "is_cloud_only");
                RequireTableColumns(connection, "tv_shows", transaction, "is_cloud_only");
            }
            if (includeCollections)
            {
                RequireTableColumns(connection, "movies", transaction, "collection_id", "collection_name");
            }
            EnsureForeignKeyIntegrity(connection, transaction, "Database schema");
        }
    }

    private static void RequireSchemaObject(
        SqliteConnection connection, string type, string name, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = $type AND name = $name;";
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$name", name);
        if (Convert.ToInt32(command.ExecuteScalar()) != 1)
            throw new InvalidOperationException($"Required SQLite {type} '{name}' is missing.");
    }

    private static void RequireTableColumns(
        SqliteConnection connection, string table, SqliteTransaction? transaction, params string[] columns)
    {
        AssertSafeSqlIdentifier(table);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"PRAGMA table_info({table});";
            using var reader = command.ExecuteReader();
            while (reader.Read()) present.Add(reader.GetString(1));
        }
        foreach (var column in columns)
            if (!present.Contains(column))
                throw new InvalidOperationException(
                    $"Required SQLite column '{table}.{column}' is missing (schema drift).");
    }

    private static void RequireColumnNullable(
        SqliteConnection connection, string table, string column, SqliteTransaction? transaction = null)
    {
        AssertSafeSqlIdentifier(table);
        AssertSafeSqlIdentifier(column);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info({table});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                var notNull = reader.GetInt32(3);
                if (notNull != 0)
                    throw new InvalidOperationException($"Column '{table}.{column}' is expected to be nullable but is NOT NULL.");
                return;
            }
        }
        throw new InvalidOperationException($"Column '{table}.{column}' was not found.");
    }

    private static int ReadIntPragma(SqliteConnection connection, string name)
    {
        AssertSafeSqlIdentifier(name);
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {name};";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static bool HasUserSchemaObjects(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type IN ('table', 'index', 'trigger', 'view') AND name NOT GLOB 'sqlite_*');";
        return Convert.ToInt32(command.ExecuteScalar()) == 1;
    }

    private static void EnsureForeignKeyIntegrity(
        SqliteConnection connection, SqliteTransaction? transaction, string context)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA foreign_key_check;";
        using var reader = command.ExecuteReader();
        if (reader.Read())
            throw new InvalidOperationException($"{context} contains foreign-key violations.");
    }

    private static string GetMigrationScript(int index, SqliteConnection connection, SqliteTransaction transaction)
    {
        if (index != 8) return MigrationScripts[index];

        // Historical v8 databases have two shapes. v9 must carry forward artwork values when those columns
        // are present, while still accepting the legacy shape where they were absent.
        var backdrop = HasTableColumn(connection, "watch_events", "backdrop_reference", transaction)
            ? "backdrop_reference" : "NULL";
        var poster = HasTableColumn(connection, "watch_events", "poster_reference", transaction)
            ? "poster_reference" : "NULL";
        return MigrationScripts[index]
            .Replace("__V8_BACKDROP__", backdrop)
            .Replace("__V8_POSTER__", poster);
    }

    private static bool HasTableColumn(
        SqliteConnection connection, string table, string column, SqliteTransaction? transaction = null)
    {
        AssertSafeSqlIdentifier(table);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info({table});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static void ExecutePragma(SqliteConnection connection, string name, string value)
    {
        AssertSafeSqlIdentifier(name);
        AssertSafeSqlIdentifier(value);
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {name} = {value};";
        command.ExecuteNonQuery();
    }

    private static void AssertSafeSqlIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || !System.Text.RegularExpressions.Regex.IsMatch(identifier, @"^[A-Za-z0-9_]+$"))
            throw new ArgumentException($"Invalid SQL identifier: {identifier}", nameof(identifier));
    }
}
