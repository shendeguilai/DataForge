CREATE TABLE classroom_rooms (
    id VARCHAR(36) PRIMARY KEY,
    name VARCHAR(60) NOT NULL UNIQUE
);

CREATE TABLE classroom_teachers (
    room_id VARCHAR(36) NOT NULL REFERENCES classroom_rooms(id),
    username VARCHAR(40) NOT NULL,
    PRIMARY KEY (room_id, username)
);

CREATE TABLE classroom_seats (
    id VARCHAR(36) PRIMARY KEY,
    room_id VARCHAR(36) NOT NULL REFERENCES classroom_rooms(id),
    seat_no INTEGER NOT NULL,
    pair_hash VARCHAR(64) UNIQUE,
    pair_until BIGINT NOT NULL,
    device_hash VARCHAR(64) UNIQUE,
    last_seen BIGINT NOT NULL,
    client_version VARCHAR(40),
    UNIQUE (room_id, seat_no)
);

CREATE TABLE classroom_visits (
    id VARCHAR(36) PRIMARY KEY,
    room_id VARCHAR(36) NOT NULL REFERENCES classroom_rooms(id),
    seat_no INTEGER NOT NULL,
    teacher VARCHAR(40) NOT NULL,
    requested_at BIGINT NOT NULL,
    accepted_at BIGINT,
    ended_at BIGINT,
    outcome VARCHAR(32) NOT NULL
);
CREATE INDEX idx_classroom_visit_room ON classroom_visits(room_id, requested_at);
CREATE INDEX idx_classroom_visit_end ON classroom_visits(ended_at);
