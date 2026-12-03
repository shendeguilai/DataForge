package cn.datacraft.classroom;

import com.fasterxml.jackson.annotation.JsonCreator;
import com.fasterxml.jackson.core.JsonProcessingException;
import com.fasterxml.jackson.databind.JavaType;
import com.fasterxml.jackson.databind.ObjectMapper;
import java.net.IDN;
import java.util.*;

final class ClassroomPolicy {
    static final int MAX_SYNC_BYTES = 1024 * 1024;
    private static final int MAX_INVENTORY = 1024;
    private static final int MAX_ENTRIES = 256;
    private static final String APP_ID = "[0-9a-f]{64}";
    private static final String REVISION = "[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}";
    private static final Rule OFF = new Rule(Mode.OFF, List.of());
    static final Rules DEFAULT = new Rules(OFF, OFF);
    static final Rules INHERIT = new Rules(null, null);

    enum Mode {
        OFF, ALLOW, BLOCK;

        @JsonCreator static Mode parse(String value) { return valueOf(value); }
    }
    enum Status { APPLIED, CONFIGURED, PENDING, UNMANAGED, UNSUPPORTED, CONFLICT, FAILED, PARTIAL }
    enum Connection { UNPAIRED, OFFLINE, AWAITING_CLIENT, POLICY_OFFLINE, ONLINE }

    record Rule(Mode mode, List<String> entries) {}
    record Rules(Rule apps, Rule web) {
        Rules effective(Rules defaults) {
            return new Rules(apps == null ? defaults.apps : apps, web == null ? defaults.web : web);
        }
    }
    record App(String id, String name, String publisher, String version, Boolean controllable) {}
    record Report(String revision, Status appsStatus, Status webStatus, String detail) {}
    record SyncInput(String version, List<App> inventory, Report report) {}
    record Sync(String revision, Rules policy, boolean scanRequested) {}
    record SeatView(String id, int number, Connection connection, Long lastContact, Long policyLastSync,
                    Long inventoryAt, boolean scanRequested, String revision, Rules overrides, Rules effective,
                    Report report, Long reportAt) {}
    record View(Rules defaults, List<SeatView> seats) {}
    record Installation(int seat, Long inventoryAt, String version, boolean controllable) {}
    record Software(String id, String name, String publisher, List<Installation> installations) {}
    record Inventory(List<Software> software, List<App> apps, Long inventoryAt) {}

    private final ObjectMapper mapper;
    private final JavaType appsType;

    ClassroomPolicy(ObjectMapper mapper) {
        this.mapper = mapper;
        appsType = mapper.getTypeFactory().constructCollectionType(List.class, App.class);
    }

    Rules rules(String json, Rules fallback) {
        return json == null ? fallback : read(json, mapper.constructType(Rules.class));
    }

    List<App> apps(ClassroomSeat seat) {
        return seat.inventoryJson == null ? List.of() : read(seat.inventoryJson, appsType);
    }

    Report report(ClassroomSeat seat) {
        return seat.policyReportJson == null ? null : read(seat.policyReportJson, mapper.constructType(Report.class));
    }

    String write(Object value) {
        try { return mapper.writeValueAsString(value); }
        catch (JsonProcessingException ex) { throw new IllegalStateException("无法保存教室使用策略", ex); }
    }

    private <T> T read(String json, JavaType type) {
        try { return mapper.readValue(json, type); }
        catch (JsonProcessingException ex) { throw new IllegalStateException("无法读取教室使用策略", ex); }
    }

    static SyncInput validateSync(SyncInput input) {
        if (input == null) throw new IllegalArgumentException("客户端状态无效");
        String version = boundedText(input.version, 40, true);
        Report report = input.report;
        if (report != null) {
            if (report.revision == null || !report.revision.matches(REVISION)
                    || report.appsStatus == null || report.webStatus == null)
                throw new IllegalArgumentException("策略回执无效");
            report = new Report(report.revision, report.appsStatus, report.webStatus, boundedText(report.detail, 1000, false));
        }
        List<App> inventory = input.inventory;
        if (inventory == null) return new SyncInput(version, null, report);
        if (inventory.size() > MAX_INVENTORY) throw new IllegalArgumentException("软件清单超出 1024 项");
        Map<String, App> validated = new LinkedHashMap<>();
        for (App app : inventory) {
            if (app == null || app.id == null || !app.id.matches(APP_ID) || app.controllable == null)
                throw new IllegalArgumentException("软件清单条目无效");
            App entry = new App(app.id, boundedText(app.name, 240, true), boundedText(app.publisher, 240, false),
                    boundedText(app.version, 120, false), app.controllable);
            if (validated.putIfAbsent(app.id, entry) != null) throw new IllegalArgumentException("软件清单包含重复条目");
        }
        return new SyncInput(version, List.copyOf(validated.values()), report);
    }

    private static String boundedText(String value, int limit, boolean required) {
        String text = value == null ? "" : value.strip();
        if (text.length() > limit || required && text.isEmpty()) throw new IllegalArgumentException("客户端上报的文字格式无效");
        return text;
    }

    static Rules validateRules(Rules rules, boolean inherit, Rules previous, Set<String> manageable) {
        if (rules == null || !inherit && (rules.apps == null || rules.web == null))
            throw new IllegalArgumentException("请选择软件和网站的使用模式");
        return new Rules(validateRule(rules.apps, previous.apps, manageable, true), validateRule(rules.web, null, Set.of(), false));
    }

    private static Rule validateRule(Rule rule, Rule previous, Set<String> manageable, boolean apps) {
        if (rule == null) return null;
        if (rule.mode == null || rule.entries == null || rule.entries.size() > MAX_ENTRIES)
            throw new IllegalArgumentException("策略名单最多包含 256 项");
        if (rule.mode == Mode.OFF) return OFF;
        Set<String> retained = previous == null ? Set.of() : Set.copyOf(previous.entries);
        Set<String> normalized = new TreeSet<>();
        for (String entry : rule.entries) {
            if (apps) {
                if (entry == null || !entry.matches(APP_ID) || !manageable.contains(entry) && !retained.contains(entry))
                    throw new IllegalArgumentException("请选择目标清单里可管控的软件");
                normalized.add(entry);
            } else normalized.add(domain(entry));
        }
        return new Rule(rule.mode, List.copyOf(normalized));
    }

    private static String domain(String entry) {
        if (entry == null || entry.length() > 254) throw new IllegalArgumentException("请输入裸域名，例如 example.com");
        String address;
        try { address = IDN.toASCII(entry.strip(), IDN.USE_STD3_ASCII_RULES).toLowerCase(Locale.ROOT); }
        catch (IllegalArgumentException ex) { throw new IllegalArgumentException("请输入裸域名，例如 example.com"); }
        if (address.endsWith(".")) address = address.substring(0, address.length() - 1);
        int dot = address.lastIndexOf('.');
        if (dot <= 0 || address.length() > 253 || !address.substring(dot + 1).matches(".*[a-z].*"))
            throw new IllegalArgumentException("请输入裸域名，例如 example.com");
        return address;
    }
}
