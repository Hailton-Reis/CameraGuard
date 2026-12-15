PRAGMA journal_mode=WAL;
PRAGMA foreign_keys=ON;
PRAGMA synchronous=NORMAL;
PRAGMA busy_timeout=5000;

CREATE TABLE IF NOT EXISTS app_meta (key TEXT PRIMARY KEY,value TEXT NOT NULL);
INSERT OR IGNORE INTO app_meta(key,value) VALUES('schema_version','8');

CREATE TABLE IF NOT EXISTS recording_sessions (
 id TEXT PRIMARY KEY, started_at_utc TEXT NOT NULL, ended_at_utc TEXT, status TEXT NOT NULL,
 root_path TEXT NOT NULL, day_key TEXT NOT NULL, stop_reason TEXT, created_at_utc TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS epochs (
 id TEXT PRIMARY KEY, session_id TEXT NOT NULL, sequence_no INTEGER NOT NULL, relative_path TEXT NOT NULL,
 started_at_utc TEXT NOT NULL, ended_at_utc TEXT, video_device_id TEXT, audio_device_id TEXT,
 capture_width INTEGER, capture_height INTEGER, capture_fps REAL, encoder TEXT, status TEXT NOT NULL,
 created_at_utc TEXT NOT NULL, FOREIGN KEY(session_id) REFERENCES recording_sessions(id), UNIQUE(session_id,sequence_no));
CREATE TABLE IF NOT EXISTS fragments (
 id INTEGER PRIMARY KEY AUTOINCREMENT, session_id TEXT NOT NULL, epoch_id TEXT NOT NULL, sequence_no INTEGER NOT NULL,
 relative_path TEXT NOT NULL, started_at_utc TEXT NOT NULL, ended_at_utc TEXT, duration_ms INTEGER, byte_size INTEGER,
 status TEXT NOT NULL, sha256 TEXT, deleted_at_utc TEXT, FOREIGN KEY(session_id) REFERENCES recording_sessions(id),
 FOREIGN KEY(epoch_id) REFERENCES epochs(id), UNIQUE(epoch_id,sequence_no));
CREATE TABLE IF NOT EXISTS protected_ranges (
 id INTEGER PRIMARY KEY AUTOINCREMENT,start_utc TEXT NOT NULL,end_utc TEXT NOT NULL,description TEXT,
 source TEXT NOT NULL DEFAULT 'manual',created_at_utc TEXT NOT NULL,CHECK(end_utc > start_utc));
CREATE TABLE IF NOT EXISTS device_events (
 id INTEGER PRIMARY KEY AUTOINCREMENT,session_id TEXT,occurred_at_utc TEXT NOT NULL,device_kind TEXT NOT NULL,
 event_type TEXT NOT NULL,old_device_id TEXT,new_device_id TEXT,details TEXT,FOREIGN KEY(session_id) REFERENCES recording_sessions(id));
CREATE TABLE IF NOT EXISTS incidents (
 id INTEGER PRIMARY KEY AUTOINCREMENT,session_id TEXT,occurred_at_utc TEXT NOT NULL,severity TEXT NOT NULL,
 code TEXT NOT NULL,message TEXT NOT NULL,recovered_at_utc TEXT,FOREIGN KEY(session_id) REFERENCES recording_sessions(id));
CREATE TABLE IF NOT EXISTS retention_actions (
 id INTEGER PRIMARY KEY AUTOINCREMENT,fragment_id INTEGER,occurred_at_utc TEXT NOT NULL,action TEXT NOT NULL,
 reason TEXT NOT NULL,relative_path TEXT,bytes_reclaimed INTEGER,FOREIGN KEY(fragment_id) REFERENCES fragments(id));
CREATE TABLE IF NOT EXISTS epoch_maintenance_actions (
 id INTEGER PRIMARY KEY AUTOINCREMENT,epoch_id TEXT NOT NULL,occurred_at_utc TEXT NOT NULL,
 action TEXT NOT NULL,details TEXT,FOREIGN KEY(epoch_id) REFERENCES epochs(id));

CREATE INDEX IF NOT EXISTS idx_sessions_day ON recording_sessions(day_key,started_at_utc);
CREATE INDEX IF NOT EXISTS idx_sessions_status ON recording_sessions(status,started_at_utc);
CREATE INDEX IF NOT EXISTS idx_epochs_session ON epochs(session_id,sequence_no);
CREATE INDEX IF NOT EXISTS idx_epochs_status ON epochs(status,ended_at_utc);
CREATE INDEX IF NOT EXISTS idx_fragments_time ON fragments(started_at_utc,ended_at_utc);
CREATE INDEX IF NOT EXISTS idx_fragments_epoch ON fragments(epoch_id,sequence_no);
CREATE INDEX IF NOT EXISTS idx_fragments_status ON fragments(status,ended_at_utc);
CREATE INDEX IF NOT EXISTS idx_fragments_session_status ON fragments(session_id,status,sequence_no);
CREATE INDEX IF NOT EXISTS idx_protected_ranges_time ON protected_ranges(start_utc,end_utc);
CREATE INDEX IF NOT EXISTS idx_device_events_session ON device_events(session_id,occurred_at_utc);
CREATE INDEX IF NOT EXISTS idx_incidents_session ON incidents(session_id,occurred_at_utc);
CREATE INDEX IF NOT EXISTS idx_retention_actions_time ON retention_actions(occurred_at_utc);
CREATE INDEX IF NOT EXISTS idx_epoch_maintenance_actions_time ON epoch_maintenance_actions(occurred_at_utc);
