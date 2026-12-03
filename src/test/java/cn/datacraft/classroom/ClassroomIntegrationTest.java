package cn.datacraft.classroom;

import cn.datacraft.user.UserService;
import com.fasterxml.jackson.databind.*;
import java.awt.image.BufferedImage;
import java.io.ByteArrayOutputStream;
import java.time.Duration;
import java.util.*;
import javax.imageio.ImageIO;
import org.junit.jupiter.api.*;
import org.springframework.beans.factory.annotation.Autowired;
import org.springframework.boot.test.autoconfigure.web.servlet.AutoConfigureMockMvc;
import org.springframework.boot.test.context.SpringBootTest;
import org.springframework.http.MediaType;
import org.springframework.test.web.servlet.*;
import org.springframework.test.web.servlet.request.*;
import static org.assertj.core.api.Assertions.*;
import static org.springframework.security.test.web.servlet.request.SecurityMockMvcRequestPostProcessors.*;
import static org.springframework.test.web.servlet.request.MockMvcRequestBuilders.*;
import static org.springframework.test.web.servlet.result.MockMvcResultMatchers.*;

@SpringBootTest(properties={"spring.datasource.url=jdbc:h2:mem:classrooms;DB_CLOSE_DELAY=-1",
        "dataforge.admin.username=admin","dataforge.invite-code=classroom-fixture","dataforge.homework.scheduling-enabled=false"})
@AutoConfigureMockMvc
class ClassroomIntegrationTest {
    static final String POLICY_SYNC = "/api/classroom/device/policy-sync";
    static final String EDITOR_ID = "a".repeat(64), TOOL_ID = "b".repeat(64);
    @Autowired MockMvc http;
    @Autowired ObjectMapper json;
    @Autowired UserService users;
    @Autowired ClassroomService service;
    @Autowired ClassroomVisits visits;
    @Autowired ClassroomSeats seats;
    String teacher, stranger, room, seat, device;

    @BeforeEach void prepare() {
        String suffix = UUID.randomUUID().toString().substring(0,8);
        teacher = "teach_"+suffix; stranger = "other_"+suffix;
        for (String name : List.of(teacher,stranger)) users.register(name,"classroom-test-password","classroom-fixture");
        room = service.create("机房 "+suffix, 2);
        service.grant(room,teacher,true);
        seat = service.detail(room,teacher).seats().get(0).id();
        device = ClassroomSharing.secret(32);
    }

    JsonNode read(ResultActions action) throws Exception {
        return json.readTree(action.andExpect(status().isOk()).andReturn().getResponse().getContentAsByteArray());
    }
    MockHttpServletRequestBuilder payload(MockHttpServletRequestBuilder req, Object data) throws Exception {
        return req.contentType(MediaType.APPLICATION_JSON).content(json.writeValueAsBytes(data));
    }
    String invite() throws Exception {
        var code = read(http.perform(post("/api/admin/classrooms/seats/"+seat+"/code").with(user("admin").roles("ADMIN")).with(csrf()))).get("code").asText();
        http.perform(payload(post("/api/classroom/device/pair"),Map.of("code",code,"key",device))).andExpect(status().isOk());
        http.perform(payload(post("/api/classroom/device/pair"),Map.of("code",code,"key",ClassroomSharing.secret(32)))).andExpect(status().isForbidden());
        beat("desktop-a");
        http.perform(payload(post("/api/classroom/rooms/"+room+"/invite").with(user(teacher)).with(csrf()),Map.of()))
                .andExpect(status().isOk()).andExpect(jsonPath("$.count").value(1));
        return beat("desktop-a").at("/offer/ticket").asText();
    }
    JsonNode beat(String desktop) throws Exception {
        return read(http.perform(payload(post("/api/classroom/device/heartbeat").header("Authorization","Bearer "+device),
                desktop==null ? Map.of("version","1.0.0") : Map.of("version","1.0.0","desktop",desktop))));
    }
    @Test void consentIsolationAndImmediateRevocation() throws Exception {
        http.perform(get("/api/classroom/rooms")).andExpect(status().isUnauthorized());
        http.perform(get("/api/classroom/rooms/"+room).with(user(stranger))).andExpect(status().isForbidden());
        http.perform(post("/api/admin/classrooms").with(user(teacher)).with(csrf())).andExpect(status().isForbidden());
        http.perform(payload(post("/api/classroom/rooms/"+room+"/invite").with(user(teacher)),Map.of())).andExpect(status().isForbidden());
        String ticket=invite();
        String visit=beat("desktop-a").at("/offer/id").asText();
        String frame="/api/classroom/seats/"+seat+"/frame?visit="+visit;
        http.perform(get(frame).with(user(teacher))).andExpect(status().isForbidden());
        http.perform(post("/api/classroom/share/frame").header("Authorization","Bearer "+ticket).contentType("image/jpeg")
                .content(new byte[]{1})).andExpect(status().isForbidden());
        var accept=post("/api/classroom/share/accept").header("Authorization","Bearer "+ticket);
        String publisher=read(http.perform(accept)).get("publisher").asText();
        http.perform(accept).andExpect(status().isConflict());
        ByteArrayOutputStream image=new ByteArrayOutputStream();
        ImageIO.write(new BufferedImage(60,40,BufferedImage.TYPE_INT_RGB),"JPEG",image);
        var send=post("/api/classroom/share/frame").header("Authorization","Bearer "+publisher).contentType("image/jpeg");
        http.perform(send.content(new byte[]{1,2})).andExpect(status().isBadRequest());
        http.perform(send.content(new byte[131073])).andExpect(status().isPayloadTooLarge());
        http.perform(send.content(image.toByteArray())).andExpect(status().isNoContent());
        http.perform(get(frame).with(user(teacher))).andExpect(status().isOk()).andExpect(content().bytes(image.toByteArray()))
                .andExpect(header().string("Cache-Control",org.hamcrest.Matchers.containsString("no-store")));
        service.grant(room,stranger,true);
        http.perform(get(frame).with(user(stranger))).andExpect(status().isForbidden());
        http.perform(delete("/api/admin/classrooms/"+room+"/teachers/"+teacher).with(user("admin").roles("ADMIN")).with(csrf()))
                .andExpect(status().isNoContent());
        http.perform(get(frame).with(user(teacher))).andExpect(status().isForbidden());
        http.perform(send).andExpect(status().isForbidden());
        assertThat(service.history(room).get(0).outcome()).isEqualTo("REVOKED");
    }
    @Test void consentEndsOnDesktopSwitchAndMovingPreservesDeviceIdentity() throws Exception {
        String ticket=invite();
        String publisher=service.accept(ticket).publisher();
        beat(null);
        assertThatThrownBy(()->service.checkPublisher(publisher)).isInstanceOf(org.springframework.web.server.ResponseStatusException.class);
        assertThat(service.detail(room,teacher).seats().get(0).online()).isTrue();
        assertThat(service.detail(room,teacher).seats().get(0).desktopReady()).isFalse();
        String target=service.detail(room,teacher).seats().get(1).id();
        service.move(seat,target);
        beat("new-desktop");
        assertThat(service.detail(room,teacher).seats()).extracting(ClassroomService.SeatView::paired).containsExactly(false,true);
        service.unpair(target);
        http.perform(payload(post("/api/classroom/device/heartbeat").header("Authorization","Bearer "+device),Map.of("version","1")))
                .andExpect(status().isForbidden());
    }
    @Test void deadlinesRestartRetentionAndExpiredCodes() throws Exception {
        var expired=service.issue(seat);
        var stored=seats.findById(seat).orElseThrow();
        stored.pairUntil=1;
        seats.saveAndFlush(stored);
        assertThatThrownBy(()->service.pair(expired.code(),device)).isInstanceOf(org.springframework.security.access.AccessDeniedException.class);
        var isolated=new ClassroomSharing(visits);
        var testRoom=new ClassroomRoom(); testRoom.id=room; testRoom.name="测试";
        long now=System.currentTimeMillis()-Duration.ofDays(31).toMillis();
        stored.lastSeen=now;
        isolated.invite(stored,testRoom,teacher,now);
        var live=isolated.current(seat,now);
        isolated.accept(live.invitation,now);
        live.frame=new byte[]{1}; live.frameAt=now;
        assertThat(isolated.current(seat,now+30000)).isNull();
        assertThat(live.frame).isNull();
        service.purgeHistory();
        assertThat(visits.findById(live.visit.id)).isEmpty();
        isolated.invite(stored,testRoom,teacher,now);
        var latest=isolated.current(seat,now);
        isolated.accept(latest.invitation,now);
        latest.frameAt=now+ClassroomSharing.LESSON-1;
        latest.deviceSeen=latest.frameAt;
        assertThat(isolated.current(seat,now+ClassroomSharing.LESSON)).isNull();
        stored.lastSeen=System.currentTimeMillis();
        isolated.invite(stored,testRoom,teacher,stored.lastSeen);
        service.recover();
        assertThat(service.history(room)).extracting(ClassroomSharing.Audit::outcome).contains("RESTARTED");
    }
    @Test void insecureNetworksAndMissingCredentialsAreRejected() throws Exception {
        http.perform(get("/api/classroom/rooms").with(user(teacher)).with(req->{req.setRemoteAddr("192.0.2.15");return req;}))
                .andExpect(status().isForbidden());
        http.perform(payload(post("/api/classroom/device/heartbeat"),Map.of("version","1"))).andExpect(status().isUnauthorized());
        http.perform(get("/api/admin/classrooms/installer").with(user("admin").roles("ADMIN")))
                .andExpect(status().isOk()).andExpect(header().exists("Content-Disposition"))
                .andExpect(result->assertThat(result.getResponse().getContentAsByteArray()).startsWith((byte)0xd0,(byte)0xcf));
    }

    @Test void policyReadsAreScopedAndWritesUseAdminCsrfOrDeviceCredentials() throws Exception {
        var admin = user("admin").roles("ADMIN");
        String view = "/api/classroom/rooms/"+room;
        String edit = "/api/admin/classrooms/"+room;
        Map<String, Object> off = Map.of("apps",rule("OFF"),"web",rule("OFF"));
        http.perform(get(view+"/policy")).andExpect(status().isUnauthorized());
        http.perform(get(view+"/policy").with(user(stranger))).andExpect(status().isForbidden());
        http.perform(get(view+"/inventory").with(user(stranger))).andExpect(status().isForbidden());
        http.perform(payload(put(edit+"/policy").with(user(teacher)).with(csrf()),off)).andExpect(status().isForbidden());
        http.perform(payload(put(edit+"/policy").with(user(teacher).roles("ADMIN")).with(csrf()),off)).andExpect(status().isForbidden());
        http.perform(payload(put(edit+"/policy").with(admin),off)).andExpect(status().isForbidden());
        http.perform(payload(post(edit+"/inventory/scan").with(user(teacher)).with(csrf()),Map.of()))
                .andExpect(status().isForbidden());
        http.perform(payload(post(POLICY_SYNC).with(admin).with(csrf()),Map.of("version","2.0.0")))
                .andExpect(status().isUnauthorized());
        http.perform(syncRequest(ClassroomSharing.secret(32),Map.of("version","2.0.0")))
                .andExpect(status().isForbidden());
        String foreignRoom = service.create("其他机房 "+room,1);
        String foreignSeat = service.detail(foreignRoom,"admin").seats().get(0).id();
        http.perform(get(view+"/inventory").param("seatId",foreignSeat).with(user(teacher))).andExpect(status().isForbidden());
        http.perform(payload(put(edit+"/seats/"+foreignSeat+"/policy").with(admin).with(csrf()),off))
                .andExpect(status().isForbidden());
        http.perform(payload(post(edit+"/inventory/scan").with(admin).with(csrf()),Map.of("seatId",foreignSeat)))
                .andExpect(status().isForbidden());

        bind(seat,device);
        http.perform(syncRequest(device,Map.of("version","2.0.0")).with(req -> {req.setRemoteAddr("192.0.2.15"); return req;}))
                .andExpect(status().isForbidden());
        http.perform(post(POLICY_SYNC).header("Authorization","Bearer "+device).contentType(MediaType.APPLICATION_JSON)
                .content(new byte[ClassroomPolicy.MAX_SYNC_BYTES+1])).andExpect(status().isPayloadTooLarge());
        assertThat(sync(device,Map.of()).at("/scanRequested").asBoolean()).isTrue();
        sync(device,Map.of("inventory",List.of(app(EDITOR_ID,true))));
        http.perform(get(view+"/inventory").param("seatId",seat).with(user(teacher)))
                .andExpect(status().isOk()).andExpect(header().string("Cache-Control",org.hamcrest.Matchers.containsString("no-store")))
                .andExpect(jsonPath("$.apps[0].publisher").value("演示发行商"));
        service.grant(room,teacher,false);
        http.perform(get(view+"/policy").with(user(teacher))).andExpect(status().isForbidden());
        http.perform(get(view+"/inventory").param("seatId",seat).with(user(teacher))).andExpect(status().isForbidden());
    }

    @Test void publishesIndependentRulesAndRestoresSeatInheritance() throws Exception {
        String otherSeat = service.detail(room,teacher).seats().get(1).id(), otherDevice = ClassroomSharing.secret(32);
        bind(seat,device);
        bind(otherSeat,otherDevice);
        JsonNode first = sync(device,Map.of("inventory",List.of(app(EDITOR_ID,true),app(TOOL_ID,false))));
        JsonNode second = sync(otherDevice,Map.of("inventory",List.of(app(EDITOR_ID,false))));
        assertThat(first.at("/policy/apps/mode").asText()).isEqualTo("OFF");
        assertThat(second.at("/policy/web/mode").asText()).isEqualTo("OFF");
        String view = "/api/classroom/rooms/"+room;
        http.perform(get(view+"/inventory").with(user(teacher))).andExpect(status().isOk())
                .andExpect(jsonPath("$.software[0].installations.length()").value(2))
                .andExpect(jsonPath("$.software[0].installations[1].seat").value(2))
                .andExpect(jsonPath("$.software[0].installations[1].controllable").value(false));

        publish(null,Map.of("apps",rule("BLOCK",TOOL_ID),"web",rule("OFF"))).andExpect(status().isBadRequest());
        publish(null,Map.of("apps",rule("OFF"),"web",rule("BLOCK","https://example.com/path"))).andExpect(status().isBadRequest());
        var roomRules = Map.of("apps",rule("BLOCK",EDITOR_ID),"web",rule("ALLOW","WWW.Example.COM.","bücher.example"));
        publish(null,roomRules).andExpect(status().isNoContent());
        JsonNode current = sync(device,Map.of());
        JsonNode other = sync(otherDevice,Map.of());
        assertThat(current.at("/revision").asText()).isNotEqualTo(first.at("/revision").asText());
        assertThat(current.at("/policy/apps/entries/0").asText()).isEqualTo(EDITOR_ID);
        assertThat(current.at("/policy/web/entries/0").asText()).isEqualTo("www.example.com");
        assertThat(current.at("/policy/web/entries/1").asText()).isEqualTo("xn--bcher-kva.example");
        publish(null,roomRules).andExpect(status().isNoContent());
        assertThat(sync(device,Map.of()).at("/revision").asText()).isEqualTo(current.at("/revision").asText());
        publish(otherSeat,Map.of("apps",rule("ALLOW",EDITOR_ID))).andExpect(status().isBadRequest());
        publish(seat,Map.of("web",rule("BLOCK","games.example"))).andExpect(status().isNoContent());
        JsonNode overridden = sync(device,Map.of());
        assertThat(overridden.at("/policy/web/mode").asText()).isEqualTo("BLOCK");
        assertThat(overridden.at("/policy/apps/mode").asText()).isEqualTo("BLOCK");
        assertThat(sync(otherDevice,Map.of()).at("/revision").asText()).isEqualTo(other.at("/revision").asText());

        publish(null,Map.of("apps",rule("ALLOW",EDITOR_ID),"web",rule("OFF"))).andExpect(status().isNoContent());
        JsonNode inherited = sync(device,Map.of());
        assertThat(inherited.at("/policy/apps/mode").asText()).isEqualTo("ALLOW");
        assertThat(inherited.at("/policy/web/mode").asText()).isEqualTo("BLOCK");
        publish(seat,Map.of()).andExpect(status().isNoContent());
        assertThat(sync(device,Map.of()).at("/policy/web/mode").asText()).isEqualTo("OFF");
        JsonNode seatPolicy = read(http.perform(get(view+"/policy").with(user(teacher)))).at("/seats/0");
        assertThat(seatPolicy.at("/overrides/web").isMissingNode()).isTrue();
    }

    @Test void currentReceiptsRemainDistinctFromStaleOfflineAndReassignedDevices() throws Exception {
        bind(seat,device);
        String view = "/api/classroom/rooms/"+room;
        String edit = "/api/admin/classrooms/"+room;
        String before = sync(device,Map.of("inventory",List.of(app(EDITOR_ID,true)))).at("/revision").asText();
        sync(device,Map.of("report",report(before,"APPLIED","CONFIGURED")));
        assertThat(policySeat(view,0).at("/report/webStatus").asText()).isEqualTo("CONFIGURED");
        publish(null,Map.of("apps",rule("OFF"),"web",rule("BLOCK","games.example"))).andExpect(status().isNoContent());
        String current = sync(device,Map.of("report",report(before,"APPLIED","APPLIED"))).at("/revision").asText();
        assertThat(current).isNotEqualTo(before);
        assertThat(policySeat(view,0).at("/report").isMissingNode()).isTrue();
        sync(device,Map.of("report",report(current,"APPLIED","FAILED")));
        assertThat(policySeat(view,0).at("/report/webStatus").asText()).isEqualTo("FAILED");
        var stored = seats.findById(seat).orElseThrow();
        stored.policyLastSync = System.currentTimeMillis() - ClassroomService.OFFLINE - 1000;
        seats.saveAndFlush(stored);
        assertThat(policySeat(view,0).at("/connection").asText()).isEqualTo("OFFLINE");
        assertThat(policySeat(view,0).at("/report/webStatus").asText()).isEqualTo("FAILED");
        beat("old-heartbeat-still-works");
        assertThat(policySeat(view,0).at("/connection").asText()).isEqualTo("POLICY_OFFLINE");

        http.perform(payload(post(edit+"/inventory/scan").with(user("admin").roles("ADMIN")).with(csrf()),Map.of("seatId",seat)))
                .andExpect(status().isOk()).andExpect(jsonPath("$.count").value(1));
        assertThat(sync(device,Map.of()).at("/scanRequested").asBoolean()).isTrue();
        assertThat(sync(device,Map.of("inventory",List.of())).at("/scanRequested").asBoolean()).isFalse();
        http.perform(get(view+"/inventory").param("seatId",seat).with(user(teacher)))
                .andExpect(status().isOk()).andExpect(jsonPath("$.apps.length()").value(0)).andExpect(jsonPath("$.inventoryAt").isNumber());
        sync(device,Map.of("inventory",List.of(app(EDITOR_ID,true))));
        String target = service.detail(room,teacher).seats().get(1).id();
        publish(target,Map.of("web",rule("ALLOW","learning.example"))).andExpect(status().isNoContent());
        service.move(seat,target);
        assertThat(policySeat(view,0).at("/inventoryAt").isMissingNode()).isTrue();
        http.perform(get(view+"/inventory").param("seatId",target).with(user(teacher)))
                .andExpect(status().isOk()).andExpect(jsonPath("$.apps[0].id").value(EDITOR_ID));
        JsonNode moved = sync(device,Map.of("report",report(current,"APPLIED","APPLIED")));
        assertThat(moved.at("/revision").asText()).isNotEqualTo(current);
        assertThat(moved.at("/policy/web/mode").asText()).isEqualTo("ALLOW");
        assertThat(policySeat(view,1).at("/report").isMissingNode()).isTrue();
        service.unpair(target);
        http.perform(syncRequest(device,Map.of("version","2.0.0"))).andExpect(status().isForbidden());
        String replacement = ClassroomSharing.secret(32);
        bind(target,replacement);
        JsonNode rebound = sync(replacement,Map.of("report",report(moved.at("/revision").asText(),"APPLIED","APPLIED")));
        assertThat(rebound.at("/revision").asText()).isNotEqualTo(moved.at("/revision").asText());
        JsonNode replacementPolicy = policySeat(view,1);
        assertThat(replacementPolicy.at("/report").isMissingNode()).isTrue();
        assertThat(replacementPolicy.at("/inventoryAt").isMissingNode()).isTrue();
    }

    private void bind(String seatId, String token) { service.pair(service.issue(seatId).code(),token); }

    private JsonNode policySeat(String view, int index) throws Exception {
        return read(http.perform(get(view+"/policy").with(user(teacher)))).at("/seats/"+index);
    }

    private ResultActions publish(String seatId, Map<String, ?> rules) throws Exception {
        String path = "/api/admin/classrooms/"+room+(seatId == null ? "" : "/seats/"+seatId)+"/policy";
        return http.perform(payload(put(path).with(user("admin").roles("ADMIN")).with(csrf()),rules));
    }

    private JsonNode sync(String token, Map<String, ?> attributes) throws Exception {
        var input = new HashMap<String,Object>(attributes);
        input.put("version","2.0.0");
        return read(http.perform(syncRequest(token,input)));
    }

    private MockHttpServletRequestBuilder syncRequest(String token, Map<String, ?> attributes) throws Exception {
        return payload(post(POLICY_SYNC).header("Authorization","Bearer "+token),attributes);
    }

    private Map<String, Object> rule(String mode, String... entries) { return Map.of("mode",mode,"entries",List.of(entries)); }

    private Map<String, Object> app(String id, boolean controllable) {
        return Map.of("id",id,"name",id.equals(EDITOR_ID) ? "A 编辑器" : "B 系统组件","publisher","演示发行商",
                "version","1.3","controllable",controllable);
    }

    private Map<String, String> report(String revision, String apps, String web) {
        return Map.of("revision",revision,"appsStatus",apps,"webStatus",web,"detail","策略验证结果");
    }
}
