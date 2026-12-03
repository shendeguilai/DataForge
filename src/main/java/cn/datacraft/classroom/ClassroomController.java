package cn.datacraft.classroom;

import com.fasterxml.jackson.core.JsonProcessingException;
import com.fasterxml.jackson.databind.DeserializationFeature;
import com.fasterxml.jackson.databind.ObjectMapper;
import com.fasterxml.jackson.databind.ObjectReader;
import jakarta.servlet.http.HttpServletRequest;
import java.io.*;
import java.security.Principal;
import java.util.*;
import javax.imageio.*;
import javax.imageio.stream.MemoryCacheImageInputStream;
import org.springframework.core.io.ClassPathResource;
import org.springframework.http.*;
import org.springframework.web.bind.annotation.*;
import org.springframework.web.server.ResponseStatusException;

@RestController
@org.springframework.boot.autoconfigure.condition.ConditionalOnWebApplication
public class ClassroomController {
    private final ClassroomService service;
    private final ObjectReader policySyncReader;
    ClassroomController(ClassroomService service, ObjectMapper json) {
        this.service = service;
        policySyncReader = json.readerFor(ClassroomPolicy.SyncInput.class)
                .with(DeserializationFeature.FAIL_ON_TRAILING_TOKENS, DeserializationFeature.FAIL_ON_NUMBERS_FOR_ENUMS);
    }

    record RoomInput(String name, int capacity) {}
    record GrantInput(String username) {}
    record MoveInput(String target) {}
    record Selection(String seatId) {}
    record PairInput(String code, String key) {}
    record Heartbeat(String version, String desktop) {}

    @GetMapping("/api/classroom/rooms")
    Object rooms(Principal user) { return service.dashboard(user.getName()); }

    @GetMapping("/api/classroom/rooms/{room}")
    Object detail(@PathVariable String room, Principal user) { return service.detail(room, user.getName()); }

    @GetMapping("/api/classroom/rooms/{room}/policy")
    Object policy(@PathVariable String room, Principal user) { return service.usagePolicy(room, user.getName()); }

    @GetMapping("/api/classroom/rooms/{room}/inventory")
    Object inventory(@PathVariable String room, @RequestParam(required = false) String seatId, Principal user) {
        return service.inventory(room, seatId, user.getName());
    }

    @PostMapping("/api/classroom/rooms/{room}/invite")
    Object invite(@PathVariable String room, @RequestBody Selection input, Principal user) {
        return Map.of("count", service.invite(room, input.seatId(), user.getName()));
    }

    @PostMapping("/api/classroom/rooms/{room}/finish") @ResponseStatus(HttpStatus.NO_CONTENT)
    void finish(@PathVariable String room, @RequestBody Selection input, Principal user) {
        service.finish(room, input.seatId(), user.getName());
    }

    @GetMapping("/api/classroom/seats/{seat}/frame")
    ResponseEntity<byte[]> frame(@PathVariable String seat, @RequestParam String visit, Principal user) {
        byte[] bytes = service.frame(seat, visit, user.getName());
        return bytes == null ? ResponseEntity.noContent().build()
                : ResponseEntity.ok().contentType(MediaType.IMAGE_JPEG).cacheControl(CacheControl.noStore()).body(bytes);
    }

    @PostMapping("/api/admin/classrooms") @ResponseStatus(HttpStatus.CREATED)
    Object create(@RequestBody RoomInput input) { return Map.of("id", service.create(input.name(), input.capacity())); }

    @PutMapping("/api/admin/classrooms/{room}/teachers") @ResponseStatus(HttpStatus.NO_CONTENT)
    void grant(@PathVariable String room, @RequestBody GrantInput input) { service.grant(room, input.username(), true); }

    @DeleteMapping("/api/admin/classrooms/{room}/teachers/{username}") @ResponseStatus(HttpStatus.NO_CONTENT)
    void revoke(@PathVariable String room, @PathVariable String username) { service.grant(room, username, false); }

    @GetMapping("/api/admin/classrooms/{room}/history")
    Object history(@PathVariable String room) { return service.history(room); }

    @PutMapping("/api/admin/classrooms/{room}/policy") @ResponseStatus(HttpStatus.NO_CONTENT)
    void publishPolicy(@PathVariable String room, @RequestBody ClassroomPolicy.Rules input, Principal user) {
        service.publishPolicy(room, null, input, user.getName());
    }

    @PutMapping("/api/admin/classrooms/{room}/seats/{seat}/policy") @ResponseStatus(HttpStatus.NO_CONTENT)
    void publishSeatPolicy(@PathVariable String room, @PathVariable String seat, @RequestBody ClassroomPolicy.Rules input, Principal user) {
        service.publishPolicy(room, seat, input, user.getName());
    }

    @PostMapping("/api/admin/classrooms/{room}/inventory/scan")
    Object scan(@PathVariable String room, @RequestBody(required = false) Selection input, Principal user) {
        return Map.of("count", service.requestInventory(room, input == null ? null : input.seatId(), user.getName()));
    }

    @PostMapping("/api/admin/classrooms/seats/{seat}/code")
    Object code(@PathVariable String seat) { return service.issue(seat); }

    @DeleteMapping("/api/admin/classrooms/seats/{seat}/device") @ResponseStatus(HttpStatus.NO_CONTENT)
    void remove(@PathVariable String seat) { service.unpair(seat); }

    @PostMapping("/api/admin/classrooms/seats/{seat}/move") @ResponseStatus(HttpStatus.NO_CONTENT)
    void move(@PathVariable String seat, @RequestBody MoveInput input) {
        if (input.target() == null) throw new IllegalArgumentException("请选择目标座位");
        service.move(seat, input.target());
    }

    @GetMapping("/api/admin/classrooms/installer")
    ResponseEntity<ClassPathResource> installer() {
        return ResponseEntity.ok().contentType(MediaType.APPLICATION_OCTET_STREAM)
                .header(HttpHeaders.CONTENT_DISPOSITION, "attachment; filename=DataForge-Classroom-x64.msi")
                .body(new ClassPathResource("classroom-client/DataForge-Classroom-x64.msi"));
    }

    @PostMapping("/api/classroom/device/pair")
    Object pair(@RequestBody PairInput input) { return service.pair(input.code(), input.key()); }

    @PostMapping("/api/classroom/device/heartbeat")
    Object heartbeat(HttpServletRequest request, @RequestBody Heartbeat input) {
        return service.heartbeat(bearer(request), input.version(), input.desktop());
    }

    @PostMapping(value = "/api/classroom/device/policy-sync", consumes = MediaType.APPLICATION_JSON_VALUE)
    Object policySync(HttpServletRequest request) throws IOException {
        String token = bearer(request);
        int limit = ClassroomPolicy.MAX_SYNC_BYTES;
        if (request.getContentLengthLong() > limit) throw new ResponseStatusException(HttpStatus.PAYLOAD_TOO_LARGE);
        byte[] bytes = request.getInputStream().readNBytes(limit + 1);
        if (bytes.length > limit) throw new ResponseStatusException(HttpStatus.PAYLOAD_TOO_LARGE);
        ClassroomPolicy.SyncInput input;
        try { input = policySyncReader.readValue(bytes); }
        catch (JsonProcessingException ex) { throw new IllegalArgumentException("客户端使用策略报文格式无效"); }
        return service.policySync(token, input);
    }

    @GetMapping("/api/classroom/share/invitation")
    Object invitation(HttpServletRequest request) { return service.invitation(bearer(request)); }

    @PostMapping("/api/classroom/share/accept")
    Object accept(HttpServletRequest request) { return service.accept(bearer(request)); }

    @PostMapping("/api/classroom/share/decline") @ResponseStatus(HttpStatus.NO_CONTENT)
    void decline(HttpServletRequest request) { service.decline(bearer(request)); }

    @PostMapping("/api/classroom/share/stop") @ResponseStatus(HttpStatus.NO_CONTENT)
    void stop(HttpServletRequest request) { service.stopPublishing(bearer(request)); }

    @PostMapping(value = "/api/classroom/share/frame", consumes = MediaType.IMAGE_JPEG_VALUE)
    @ResponseStatus(HttpStatus.NO_CONTENT)
    void publish(HttpServletRequest request) throws IOException {
        String token = bearer(request);
        service.checkPublisher(token);
        final int limit = 128 * 1024;
        if (request.getContentLengthLong() > limit) throw new ResponseStatusException(HttpStatus.PAYLOAD_TOO_LARGE);
        byte[] bytes = request.getInputStream().readNBytes(limit + 1);
        if (bytes.length > limit) throw new ResponseStatusException(HttpStatus.PAYLOAD_TOO_LARGE);
        if (!isThumbnail(bytes)) throw new IllegalArgumentException("需要最长边不超过 960 像素的 JPEG 缩略图");
        service.publish(token, bytes);
    }

    private static boolean isThumbnail(byte[] bytes) {
        if (bytes.length < 4 || bytes[0] != (byte) 0xff || bytes[1] != (byte) 0xd8 ||
                bytes[bytes.length - 2] != (byte) 0xff || bytes[bytes.length - 1] != (byte) 0xd9) return false;
        ImageReader reader = ImageIO.getImageReadersByFormatName("JPEG").next();
        // Keep ImageIO's input buffer in memory as well as the displayed thumbnail.
        try (var stream = new MemoryCacheImageInputStream(new ByteArrayInputStream(bytes))) {
            reader.setInput(stream, true, true);
            int width = reader.getWidth(0), height = reader.getHeight(0);
            return width > 0 && height > 0 && width <= 960 && height <= 960 && reader.read(0) != null;
        } catch (IOException | IllegalArgumentException invalid) {
            return false;
        } finally { reader.dispose(); }
    }

    private static String bearer(HttpServletRequest request) {
        String header = request.getHeader(HttpHeaders.AUTHORIZATION);
        if (header == null || !header.matches("Bearer [A-Za-z0-9_-]{43}"))
            throw new ResponseStatusException(HttpStatus.UNAUTHORIZED, "缺少本次操作的凭据");
        return header.substring(7);
    }
}
