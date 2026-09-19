-- Migration 002: give Season and AirDay an "unknown" row.
--
-- Anime.SeasonKey and Anime.AirDayKey are NOT NULL with a foreign key, and
-- Microsoft.Data.Sqlite opens connections with PRAGMA foreign_keys=1, so a
-- lookup miss (AniTrakDictionary returning 0) makes the whole INSERT fail with
-- "FOREIGN KEY constraint failed". MAL legitimately omits both fields for
-- movies, OVAs and unannounced shows, so that miss is normal, not an error.
--
-- MediaType already has "unknown" (1) and OriginalSource has "other" (1);
-- Season and AirDay had no neutral value. These two rows add one, so an
-- unknown value can be stored as a fact rather than failing the write.
--
-- Additive and idempotent: no existing row changes, and the reference ids
-- already in use (Season 1-4, AirDay 1-7) are untouched.

BEGIN TRANSACTION;

INSERT INTO Season (SeasonId, Name)
SELECT 5, 'unknown'
WHERE NOT EXISTS (SELECT 1 FROM Season WHERE SeasonId = 5);

INSERT INTO AirDay (AirDayId, Name)
SELECT 8, 'unknown'
WHERE NOT EXISTS (SELECT 1 FROM AirDay WHERE AirDayId = 8);

COMMIT;
