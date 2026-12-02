package cn.datacraft.classroom;

import jakarta.persistence.*;

@Entity
@Table(name = "classroom_visits", indexes = {
        @Index(name = "idx_classroom_visit_room", columnList = "room_id,requested_at"),
        @Index(name = "idx_classroom_visit_end", columnList = "ended_at")})
class ClassroomVisit {
    @Id @Column(length = 36) String id;
    @Column(name = "room_id", nullable = false, length = 36) String roomId;
    @Column(name = "seat_no", nullable = false) int seatNo;
    @Column(nullable = false, length = 40) String teacher;
    @Column(name = "requested_at", nullable = false) long requestedAt;
    @Column(name = "accepted_at") Long acceptedAt;
    @Column(name = "ended_at") Long endedAt;
    @Column(nullable = false, length = 32) String outcome;
}
