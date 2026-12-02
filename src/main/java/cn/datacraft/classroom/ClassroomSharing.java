package cn.datacraft.classroom;

import java.security.SecureRandom;
import java.time.Duration;
import java.util.*;
import org.springframework.http.HttpStatus;
import org.springframework.web.server.ResponseStatusException;

/** Volatile consent and frames belong to this single application instance. Only the audit is durable. */
final class ClassroomSharing {
    static final long FRAME_TTL = Duration.ofSeconds(30).toMillis();
    static final long LESSON = Duration.ofMinutes(45).toMillis();
    private static final long INVITATION = Duration.ofMinutes(2).toMillis();
    private static final SecureRandom RANDOM = new SecureRandom();
    private final ClassroomVisits visits;
    private final Map<String, Live> live = new HashMap<>();
    private record Ended(String outcome, long at) {}
    private final Map<String, Ended> recent = new HashMap<>();

    ClassroomSharing(ClassroomVisits visits) { this.visits = visits; }

    static String secret(int bytes) {
        byte[] random = new byte[bytes];
        RANDOM.nextBytes(random);
        return Base64.getUrlEncoder().withoutPadding().encodeToString(random);
    }

    static final class Live {
        final ClassroomVisit visit;
        final String roomName;
        final String invitation = secret(32);
        String upload;
        long frameAt;
        long deviceSeen;
        byte[] frame;
        Live(ClassroomVisit visit, String roomName) { this.visit = visit; this.roomName = roomName; }
        long expires() {
            return visit.requestedAt + (upload == null ? INVITATION : LESSON);
        }
    }

    record Offer(String id, String room, int seat, String teacher, long expiresAt, long serverTime, String ticket, String state) {}
    record Audit(int seat, String teacher, long requestedAt, Long acceptedAt, Long endedAt, String outcome) {}

    Live current(String seat, long now) {
        Live entry = live.get(seat);
        if (entry == null) return null;
        boolean stale = entry.upload != null && now - Math.max(entry.frameAt, entry.visit.acceptedAt) >= FRAME_TTL;
        boolean disconnected = now - entry.deviceSeen >= ClassroomService.OFFLINE;
        if (now >= entry.expires() || stale || disconnected) {
            end(seat, stale || disconnected ? "INTERRUPTED" : "EXPIRED", now);
            return null;
        }
        return entry;
    }

    boolean invite(ClassroomSeat seat, ClassroomRoom room, String teacher, long now) {
        if (current(seat.id, now) != null) return false;
        ClassroomVisit visit = new ClassroomVisit();
        visit.id = UUID.randomUUID().toString();
        visit.roomId = room.id;
        visit.seatNo = seat.number;
        visit.teacher = teacher;
        visit.requestedAt = now;
        visit.outcome = "PENDING";
        visits.save(visit);
        Live entry = new Live(visit, room.name);
        entry.deviceSeen = seat.lastSeen;
        live.put(seat.id, entry);
        return true;
    }

    Offer offer(Live entry) {
        if (entry == null) return null;
        return new Offer(entry.visit.id, entry.roomName, entry.visit.seatNo, entry.visit.teacher,
                entry.expires(), System.currentTimeMillis(), entry.upload == null ? entry.invitation : null, entry.visit.outcome);
    }

    String stationFor(String token, boolean publisher, long now) {
        if (token != null && token.length() == 43) {
            for (String station : List.copyOf(live.keySet())) {
                Live entry = current(station, now);
                if (entry != null && token.equals(publisher ? entry.upload : entry.invitation)) return station;
            }
        }
        throw new ResponseStatusException(HttpStatus.FORBIDDEN, "本次课堂邀请已结束");
    }

    String accept(String ticket, long now) {
        Live entry = live.get(stationFor(ticket, false, now));
        if (entry.upload != null) throw new ResponseStatusException(HttpStatus.CONFLICT, "邀请已经使用");
        entry.visit.acceptedAt = now;
        entry.visit.outcome = "SHARING";
        visits.save(entry.visit);
        entry.upload = secret(32);
        return entry.upload;
    }

    void end(String seat, String reason, long now) {
        Live entry = live.remove(seat);
        if (entry == null) return;
        entry.frame = null;
        recent.put(seat, new Ended(reason, now));
        entry.visit.endedAt = now;
        entry.visit.outcome = reason;
        visits.save(entry.visit);
    }

    String lastOutcome(String seat, long now) {
        Ended end = recent.get(seat);
        return end != null && now - end.at < 90_000 ? end.outcome : "IDLE";
    }

    void sweep(long now) {
        List.copyOf(live.keySet()).forEach(seat -> current(seat, now));
        recent.values().removeIf(end -> now - end.at >= 90_000);
    }

    List<Audit> history(String room) {
        return visits.findTop50ByRoomIdOrderByRequestedAtDesc(room).stream()
                .map(v -> new Audit(v.seatNo, v.teacher, v.requestedAt, v.acceptedAt, v.endedAt, v.outcome)).toList();
    }
}
