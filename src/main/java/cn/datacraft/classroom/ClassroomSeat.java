package cn.datacraft.classroom;

import jakarta.persistence.*;

@Entity
@Table(name = "classroom_seats", uniqueConstraints = @UniqueConstraint(columnNames = {"room_id", "seat_no"}))
class ClassroomSeat {
    @Id @Column(length = 36) String id;
    @Column(name = "room_id", nullable = false, length = 36) String roomId;
    @Column(name = "seat_no", nullable = false) int number;
    @Column(name = "pair_hash", unique = true, length = 64) String pairHash;
    @Column(name = "pair_until", nullable = false) long pairUntil;
    @Column(name = "device_hash", unique = true, length = 64) String deviceHash;
    @Column(name = "last_seen", nullable = false) long lastSeen;
    @Column(name = "client_version", length = 40) String version;

    void clear() {
        pairHash = null;
        pairUntil = 0;
        deviceHash = null;
        lastSeen = 0;
        version = null;
    }
}
