package cn.datacraft.classroom;

import jakarta.persistence.*;
import org.hibernate.annotations.DynamicUpdate;
import java.util.UUID;

@Entity
@DynamicUpdate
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
    @Column(name = "policy_override_json", columnDefinition = "TEXT") String policyOverrideJson;
    @Column(name = "policy_revision", length = 36) String policyRevision;
    @Column(name = "policy_last_sync") Long policyLastSync;
    @Column(name = "policy_report_json", columnDefinition = "TEXT") String policyReportJson;
    @Column(name = "policy_report_at") Long policyReportAt;
    @Column(name = "inventory_json", columnDefinition = "TEXT") String inventoryJson;
    @Column(name = "inventory_at") Long inventoryAt;
    @Column(name = "inventory_scan_requested") Boolean inventoryScanRequested;

    String revision() { return policyRevision == null ? id : policyRevision; }

    void revisePolicy() {
        policyRevision = UUID.randomUUID().toString();
        policyReportJson = null;
        policyReportAt = null;
    }

    void clear() {
        pairHash = null;
        pairUntil = 0;
        deviceHash = null;
        lastSeen = 0;
        version = null;
        policyLastSync = null;
        policyReportJson = null;
        policyReportAt = null;
        inventoryJson = null;
        inventoryAt = null;
        inventoryScanRequested = null;
    }
}
