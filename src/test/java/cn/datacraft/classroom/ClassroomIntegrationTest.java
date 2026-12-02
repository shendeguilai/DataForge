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
}
