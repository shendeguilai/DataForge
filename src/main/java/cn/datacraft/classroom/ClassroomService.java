package cn.datacraft.classroom;

import cn.datacraft.user.*;
import com.fasterxml.jackson.databind.ObjectMapper;
import jakarta.annotation.PostConstruct;
import org.springframework.http.HttpStatus;
import org.springframework.scheduling.annotation.Scheduled;
import org.springframework.security.access.AccessDeniedException;
import org.springframework.stereotype.Service;
import org.springframework.transaction.support.TransactionTemplate;
import org.springframework.web.server.ResponseStatusException;
import java.nio.charset.StandardCharsets;
import java.security.*;
import java.time.Duration;
import java.util.*;

@Service
@org.springframework.boot.autoconfigure.condition.ConditionalOnWebApplication
public class ClassroomService {
    static final long OFFLINE = 90_000;
    private final ClassroomRooms rooms;
    private final ClassroomSeats seats;
    private final ClassroomVisits visits;
    private final ClassroomSharing sharing;
    private final ClassroomPolicy policy;
    private final UserAccountRepository users;
    private final TransactionTemplate tx;
    private final Map<String, String> desktops = new HashMap<>();

    ClassroomService(ClassroomRooms rooms, ClassroomSeats seats, ClassroomVisits visits,
                     UserAccountRepository users, TransactionTemplate tx, ObjectMapper json) {
        this.rooms = rooms;
        this.seats = seats;
        this.visits = visits;
        this.users = users;
        this.tx = tx;
        sharing = new ClassroomSharing(visits);
        policy = new ClassroomPolicy(json);
    }

    @PostConstruct void recover() { visits.closeInterrupted(System.currentTimeMillis()); }
    @Scheduled(fixedDelay = 2000) synchronized void expire() { sharing.sweep(System.currentTimeMillis()); }
    @Scheduled(fixedDelay = 3_600_000) synchronized void purgeHistory() {
        visits.purge(System.currentTimeMillis() - Duration.ofDays(30).toMillis());
    }

    public record RoomView(String id, String name, int capacity, int online, Set<String> teachers) {}
    public record SeatView(String id, int number, boolean paired, boolean online, boolean desktopReady,
                           long lastSeen, String version, String state, String visit, boolean mine, long frameAt) {}
    public record Dashboard(boolean admin, List<RoomView> rooms) {}
    public record RoomDetail(RoomView room, List<SeatView> seats, long serverTime) {}
    public record Paired(String room, int seat) {}
    public record Pulse(ClassroomSharing.Offer offer) {}
    public record Code(String code, long expiresAt) {}

    private UserAccount actor(String name) {
        return users.findByUsername(name).filter(UserAccount::isEnabled)
                .orElseThrow(() -> new AccessDeniedException("账号未获授权"));
    }
    private boolean admin(UserAccount user) { return "ADMIN".equals(user.getRole()); }
    private boolean allowed(UserAccount user, ClassroomRoom room) {
        return admin(user) || room.teachers.contains(user.getUsername());
    }
    private ClassroomRoom room(String id) {
        return rooms.findById(id).orElseThrow(() -> new NoSuchElementException("教室不存在"));
    }
    private ClassroomRoom accessible(String id, UserAccount user) {
        ClassroomRoom room = room(id);
        if (!allowed(user, room)) throw new AccessDeniedException("没有该教室的访问权限");
        return room;
    }
    private ClassroomSeat seat(String id) {
        return seats.findById(id).orElseThrow(() -> new NoSuchElementException("座位不存在"));
    }
    private ClassroomSeat roomSeat(String roomId, String id) {
        ClassroomSeat seat = seat(id);
        if (!roomId.equals(seat.roomId)) throw new AccessDeniedException("座位不在该教室");
        return seat;
    }
    private void requireAdmin(String name) {
        if (!admin(actor(name))) throw new AccessDeniedException("只有管理员可以管理使用策略");
    }
    private ClassroomSeat device(String token) {
        return seats.findByDeviceHash(hash(token)).orElseThrow(() -> new AccessDeniedException("设备凭据已失效"));
    }
    private boolean online(ClassroomSeat seat, long now) {
        return seat.deviceHash != null && seat.lastSeen > now - OFFLINE;
    }
    private RoomView roomView(ClassroomRoom room, List<ClassroomSeat> members, UserAccount user, long now) {
        return new RoomView(room.id, room.name, members.size(), (int) members.stream().filter(s -> online(s, now)).count(),
                admin(user) ? new TreeSet<>(room.teachers) : null);
    }

    public synchronized Dashboard dashboard(String name) {
        UserAccount user = actor(name);
        long now = System.currentTimeMillis();
        return new Dashboard(admin(user), rooms.findAllByOrderByName().stream().filter(r -> allowed(user, r))
                .map(r -> roomView(r, seats.findByRoomIdOrderByNumber(r.id), user, now)).toList());
    }

    public synchronized RoomDetail detail(String id, String name) {
        UserAccount user = actor(name);
        ClassroomRoom room = accessible(id, user);
        long now = System.currentTimeMillis();
        List<ClassroomSeat> members = seats.findByRoomIdOrderByNumber(id);
        return new RoomDetail(roomView(room, members, user, now), members.stream().map(s -> {
            var live = sharing.current(s.id, now);
            boolean mine = live != null && live.visit.teacher.equals(name);
            return new SeatView(s.id, s.number, s.deviceHash != null, online(s, now),
                    online(s, now) && desktops.containsKey(s.id), s.lastSeen, s.version,
                    live == null ? sharing.lastOutcome(s.id, now) : live.visit.outcome,
                    live == null ? null : live.visit.id, mine, mine ? live.frameAt : 0);
        }).toList(), now);
    }

    public synchronized String create(String name, int capacity) {
        if (name == null || name.isBlank() || name.strip().length() > 60 || capacity < 1 || capacity > 16)
            throw new IllegalArgumentException("请输入教室名称和 1 至 16 个座位");
        return tx.execute(status -> {
            ClassroomRoom room = new ClassroomRoom();
            room.id = UUID.randomUUID().toString();
            room.name = name.strip();
            rooms.saveAndFlush(room);
            for (int number = 1; number <= capacity; number++) {
                ClassroomSeat seat = new ClassroomSeat();
                seat.id = UUID.randomUUID().toString();
                seat.roomId = room.id;
                seat.number = number;
                seats.save(seat);
            }
            return room.id;
        });
    }

    public synchronized void grant(String id, String username, boolean add) {
        ClassroomRoom room = room(id);
        String name = username == null ? "" : username.strip().toLowerCase(Locale.ROOT);
        if (add) {
            UserAccount user = users.findByUsername(name).filter(UserAccount::isEnabled)
                    .orElseThrow(() -> new IllegalArgumentException("找不到已启用的教师账号"));
            if (admin(user)) throw new IllegalArgumentException("管理员已拥有教室权限");
            room.teachers.add(name);
        } else room.teachers.remove(name);
        rooms.saveAndFlush(room);
        if (!add) {
            long now = System.currentTimeMillis();
            for (ClassroomSeat seat : seats.findByRoomIdOrderByNumber(id)) {
                var live = sharing.current(seat.id, now);
                if (live != null && live.visit.teacher.equals(name)) sharing.end(seat.id, "REVOKED", now);
            }
        }
    }

    public synchronized Code issue(String id) {
        ClassroomSeat seat = seat(id);
        if (seat.deviceHash != null) throw new IllegalArgumentException("请先解除原设备绑定");
        String code = ClassroomSharing.secret(12);
        seat.pairHash = hash(code);
        seat.pairUntil = System.currentTimeMillis() + Duration.ofMinutes(10).toMillis();
        seats.saveAndFlush(seat);
        return new Code(code, seat.pairUntil);
    }

    public synchronized Paired pair(String code, String key) {
        if (code == null || !code.matches("[A-Za-z0-9_-]{16}") || key == null || !key.matches("[A-Za-z0-9_-]{43}"))
            throw new IllegalArgumentException("配对信息格式有误");
        ClassroomSeat seat = seats.findByPairHash(hash(code)).filter(s -> s.pairUntil > System.currentTimeMillis())
                .orElseThrow(() -> new AccessDeniedException("配对码无效或过期"));
        String digest = hash(key);
        if (seat.deviceHash != null && !seat.deviceHash.equals(digest)) throw new AccessDeniedException("配对码已使用");
        if (seat.deviceHash == null) {
            seat.revisePolicy();
            seat.inventoryScanRequested = true;
        }
        seat.deviceHash = digest;
        seats.saveAndFlush(seat);
        return new Paired(room(seat.roomId).name, seat.number);
    }

    public synchronized void unpair(String id) {
        ClassroomSeat seat = seat(id);
        seat.clear();
        seats.saveAndFlush(seat);
        desktops.remove(id);
        sharing.end(id, "REVOKED", System.currentTimeMillis());
    }

    public synchronized void move(String from, String to) {
        tx.executeWithoutResult(status -> {
            ClassroomSeat source = seat(from);
            ClassroomSeat target = seat(to);
            if (source.deviceHash == null || target.deviceHash != null)
                throw new IllegalArgumentException("请选择已绑定的设备和空座位");
            String credential = source.deviceHash;
            String version = source.version;
            long seen = source.lastSeen;
            String inventory = source.inventoryJson;
            Long inventoryAt = source.inventoryAt;
            source.clear();
            seats.saveAndFlush(source);
            target.clear();
            target.deviceHash = credential;
            target.version = version;
            target.lastSeen = seen;
            target.inventoryJson = inventory;
            target.inventoryAt = inventoryAt;
            target.inventoryScanRequested = true;
            target.revisePolicy();
            seats.saveAndFlush(target);
        });
        desktops.remove(from);
        desktops.remove(to);
        sharing.end(from, "MOVED", System.currentTimeMillis());
    }

    public synchronized Pulse heartbeat(String token, String version, String desktop) {
        ClassroomSeat seat = device(token);
        if (version == null || version.isBlank() || version.length() > 40 ||
                (desktop != null && !desktop.matches("[a-zA-Z0-9-]{1,64}")))
            throw new IllegalArgumentException("客户端状态无效");
        long now = System.currentTimeMillis();
        if (!online(seat, now) || !Objects.equals(desktop, desktops.get(seat.id)))
            sharing.end(seat.id, "INTERRUPTED", now);
        if (desktop == null) desktops.remove(seat.id); else desktops.put(seat.id, desktop);
        seat.lastSeen = now;
        seat.version = version;
        seats.saveAndFlush(seat);
        var live = sharing.current(seat.id, now);
        if (live != null && users.findByUsername(live.visit.teacher).filter(UserAccount::isEnabled).isEmpty()) {
            sharing.end(seat.id, "REVOKED", now);
            live = null;
        }
        if (live != null) live.deviceSeen = now;
        return new Pulse(sharing.offer(live));
    }

    public synchronized ClassroomPolicy.Sync policySync(String token, ClassroomPolicy.SyncInput update) {
        ClassroomSeat seat = device(token);
        var input = ClassroomPolicy.validateSync(update);
        long now = System.currentTimeMillis();
        seat.version = input.version();
        seat.policyLastSync = now;
        if (input.inventory() != null) {
            seat.inventoryJson = policy.write(input.inventory());
            seat.inventoryAt = now;
            seat.inventoryScanRequested = false;
        }
        if (input.report() != null && seat.revision().equals(input.report().revision())) {
            seat.policyReportJson = policy.write(input.report());
            seat.policyReportAt = now;
        }
        seats.saveAndFlush(seat);
        return new ClassroomPolicy.Sync(seat.revision(), overrides(seat).effective(defaults(room(seat.roomId))),
                Boolean.TRUE.equals(seat.inventoryScanRequested));
    }

    public synchronized ClassroomPolicy.View usagePolicy(String roomId, String name) {
        var defaults = defaults(accessible(roomId, actor(name)));
        long now = System.currentTimeMillis();
        var views = seats.findByRoomIdOrderByNumber(roomId).stream().map(seat -> {
            var overrides = overrides(seat);
            var report = policy.report(seat);
            boolean currentReport = report != null && seat.revision().equals(report.revision());
            Long lastContact = Math.max(seat.lastSeen, seat.policyLastSync == null ? 0 : seat.policyLastSync);
            return new ClassroomPolicy.SeatView(seat.id, seat.number, policyConnection(seat, now, lastContact),
                    lastContact == 0 ? null : lastContact, seat.policyLastSync, seat.inventoryAt,
                    Boolean.TRUE.equals(seat.inventoryScanRequested), seat.revision(), overrides, overrides.effective(defaults),
                    currentReport ? report : null, currentReport ? seat.policyReportAt : null);
        }).toList();
        return new ClassroomPolicy.View(defaults, views);
    }

    private static ClassroomPolicy.Connection policyConnection(ClassroomSeat seat, long now, long lastContact) {
        if (seat.deviceHash == null) return ClassroomPolicy.Connection.UNPAIRED;
        if (lastContact <= now - OFFLINE) return ClassroomPolicy.Connection.OFFLINE;
        if (seat.policyLastSync == null) return ClassroomPolicy.Connection.AWAITING_CLIENT;
        if (seat.policyLastSync <= now - OFFLINE) return ClassroomPolicy.Connection.POLICY_OFFLINE;
        return ClassroomPolicy.Connection.ONLINE;
    }

    public synchronized ClassroomPolicy.Inventory inventory(String roomId, String seatId, String name) {
        accessible(roomId, actor(name));
        if (seatId != null) {
            ClassroomSeat seat = roomSeat(roomId, seatId);
            return new ClassroomPolicy.Inventory(null, policy.apps(seat), seat.inventoryAt);
        }
        Map<String, ClassroomPolicy.Software> software = new HashMap<>();
        for (ClassroomSeat seat : policyTargets(roomId, null)) {
            for (var app : policy.apps(seat)) {
                var installed = software.computeIfAbsent(app.id(), id ->
                        new ClassroomPolicy.Software(id, app.name(), app.publisher(), new ArrayList<>()));
                installed.installations().add(new ClassroomPolicy.Installation(seat.number, seat.inventoryAt,
                        app.version(), app.controllable()));
            }
        }
        var summary = software.values().stream().sorted(Comparator
                .comparing(ClassroomPolicy.Software::name, String.CASE_INSENSITIVE_ORDER)
                .thenComparing(ClassroomPolicy.Software::publisher, String.CASE_INSENSITIVE_ORDER)
                .thenComparing(ClassroomPolicy.Software::id)).toList();
        return new ClassroomPolicy.Inventory(summary, null, null);
    }

    public synchronized int requestInventory(String roomId, String seatId, String name) {
        requireAdmin(name);
        room(roomId);
        var targets = policyTargets(roomId, seatId);
        for (ClassroomSeat target : targets) target.inventoryScanRequested = true;
        seats.saveAllAndFlush(targets);
        return targets.size();
    }

    public synchronized void publishPolicy(String roomId, String seatId, ClassroomPolicy.Rules update, String name) {
        requireAdmin(name);
        tx.executeWithoutResult(status -> {
            ClassroomRoom room = room(roomId);
            var defaults = defaults(room);
            if (seatId == null) {
                List<ClassroomSeat> members = seats.findByRoomIdOrderByNumber(roomId);
                var next = ClassroomPolicy.validateRules(update, false, defaults, manageableApps(members));
                if (next.equals(defaults)) return;
                room.policyJson = policy.write(next);
                rooms.save(room);
                for (ClassroomSeat seat : members) {
                    var overrides = overrides(seat);
                    if (!overrides.effective(defaults).equals(overrides.effective(next))) {
                        seat.revisePolicy();
                        seats.save(seat);
                    }
                }
            } else {
                ClassroomSeat seat = roomSeat(roomId, seatId);
                var previous = overrides(seat);
                var next = ClassroomPolicy.validateRules(update, true, previous, manageableApps(List.of(seat)));
                if (next.equals(previous)) return;
                seat.policyOverrideJson = next.equals(ClassroomPolicy.INHERIT) ? null : policy.write(next);
                if (!previous.effective(defaults).equals(next.effective(defaults))) seat.revisePolicy();
                seats.save(seat);
            }
        });
    }

    private List<ClassroomSeat> policyTargets(String roomId, String seatId) {
        var members = seatId == null ? seats.findByRoomIdOrderByNumber(roomId) : List.of(roomSeat(roomId, seatId));
        return members.stream().filter(seat -> seat.deviceHash != null).toList();
    }

    private Set<String> manageableApps(List<ClassroomSeat> members) {
        Set<String> ids = new HashSet<>();
        for (ClassroomSeat seat : members) {
            if (seat.deviceHash == null) continue;
            for (var app : policy.apps(seat)) if (app.controllable()) ids.add(app.id());
        }
        return ids;
    }

    private ClassroomPolicy.Rules defaults(ClassroomRoom room) {
        return policy.rules(room.policyJson, ClassroomPolicy.DEFAULT);
    }

    private ClassroomPolicy.Rules overrides(ClassroomSeat seat) {
        return policy.rules(seat.policyOverrideJson, ClassroomPolicy.INHERIT);
    }

    public synchronized int invite(String id, String seatId, String name) {
        ClassroomRoom room = accessible(id, actor(name));
        long now = System.currentTimeMillis();
        List<ClassroomSeat> members = seats.findByRoomIdOrderByNumber(id);
        if (seatId != null && members.stream().noneMatch(s -> s.id.equals(seatId)))
            throw new IllegalArgumentException("座位不在该教室");
        int count = 0;
        for (ClassroomSeat seat : members) {
            if ((seatId == null || seatId.equals(seat.id)) && online(seat, now) && desktops.containsKey(seat.id)
                    && sharing.invite(seat, room, name, now)) count++;
        }
        return count;
    }

    public synchronized void finish(String roomId, String seatId, String name) {
        UserAccount user = actor(name);
        accessible(roomId, user);
        long now = System.currentTimeMillis();
        for (ClassroomSeat seat : seats.findByRoomIdOrderByNumber(roomId)) {
            if (seatId != null && !seat.id.equals(seatId)) continue;
            var live = sharing.current(seat.id, now);
            if (live != null && (live.visit.teacher.equals(name) || admin(user))) sharing.end(seat.id, "ENDED", now);
        }
    }

    public synchronized byte[] frame(String id, String visitId, String name) {
        ClassroomSeat seat = seat(id);
        accessible(seat.roomId, actor(name));
        var live = sharing.current(id, System.currentTimeMillis());
        if (live == null || !live.visit.teacher.equals(name) || !live.visit.id.equals(visitId) || live.upload == null)
            throw new AccessDeniedException("没有本次共享的访问权限");
        return live.frame;
    }
    public synchronized List<ClassroomSharing.Audit> history(String roomId) { return sharing.history(roomId); }
    public synchronized ClassroomSharing.Offer invitation(String ticket) {
        long now = System.currentTimeMillis();
        return sharing.offer(sharing.current(sharing.stationFor(ticket, false, now), now));
    }
    public record Consent(String publisher, long remainingMillis) {}
    public synchronized Consent accept(String ticket) {
        long now = System.currentTimeMillis();
        String publisher = sharing.accept(ticket, now);
        var live = sharing.current(sharing.stationFor(publisher, true, now), now);
        return new Consent(publisher, live.expires() - now);
    }
    public synchronized void decline(String ticket) {
        long now = System.currentTimeMillis();
        String seat = sharing.stationFor(ticket, false, now);
        if (sharing.current(seat, now).upload == null) sharing.end(seat, "DECLINED", now);
    }
    public synchronized void stopPublishing(String token) {
        long now = System.currentTimeMillis();
        sharing.end(sharing.stationFor(token, true, now), "ENDED", now);
    }
    public synchronized void checkPublisher(String token) { sharing.stationFor(token, true, System.currentTimeMillis()); }
    public synchronized void publish(String token, byte[] frame) {
        long now = System.currentTimeMillis();
        var live = sharing.current(sharing.stationFor(token, true, now), now);
        if (now - live.frameAt < 4_000) throw new ResponseStatusException(HttpStatus.TOO_MANY_REQUESTS);
        live.frame = frame;
        live.frameAt = now;
    }

    private static String hash(String text) {
        try {
            return HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(text.getBytes(StandardCharsets.UTF_8)));
        } catch (NoSuchAlgorithmException ex) { throw new IllegalStateException(ex); }
    }
}
