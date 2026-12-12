CREATE TABLE IF NOT EXISTS runs (
    run_hash TEXT PRIMARY KEY,
    client_id TEXT NOT NULL,
    submitted_at TEXT NOT NULL,
    recorder_version TEXT,
    game_version TEXT,
    vocab_hash TEXT,
    character TEXT NOT NULL,
    ascension INTEGER NOT NULL DEFAULT 0,
    game_mode TEXT,
    outcome TEXT NOT NULL,
    floor INTEGER NOT NULL DEFAULT 0,
    act INTEGER NOT NULL DEFAULT 1,
    is_multiplayer INTEGER NOT NULL DEFAULT 0,
    player_count INTEGER NOT NULL DEFAULT 1,
    has_modded INTEGER NOT NULL DEFAULT 0,
    duration_sec REAL DEFAULT 0,
    killed_by TEXT,
    total_damage INTEGER DEFAULT 0,
    deck_size INTEGER DEFAULT 0,
    human_steps INTEGER DEFAULT 0,
    attempts INTEGER DEFAULT 1,
    summary_json TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_runs_char_mod_out ON runs(character, has_modded, outcome);
CREATE INDEX IF NOT EXISTS idx_runs_submitted_at ON runs(submitted_at DESC);

CREATE TABLE IF NOT EXISTS card_pick_agg (
    character TEXT NOT NULL,
    vanilla_only INTEGER NOT NULL,
    card_id TEXT NOT NULL,
    offered INTEGER NOT NULL DEFAULT 0,
    picked INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (character, vanilla_only, card_id)
);

CREATE TABLE IF NOT EXISTS rate_limits (
    ip_hash TEXT NOT NULL,
    hour_bucket TEXT NOT NULL,
    count INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (ip_hash, hour_bucket)
);
