package cn.datacraft.config;

import cn.datacraft.classroom.ClassroomService;
import com.fasterxml.jackson.databind.ObjectMapper;
import jakarta.servlet.http.Cookie;
import java.nio.charset.StandardCharsets;
import java.util.Base64;
import org.junit.jupiter.api.Test;
import org.springframework.beans.factory.annotation.Autowired;
import org.springframework.boot.test.autoconfigure.web.servlet.AutoConfigureMockMvc;
import org.springframework.boot.test.context.SpringBootTest;
import org.springframework.http.*;
import org.springframework.security.authentication.UsernamePasswordAuthenticationToken;
import org.springframework.security.core.authority.AuthorityUtils;
import org.springframework.security.core.context.SecurityContextImpl;
import org.springframework.security.web.context.HttpSessionSecurityContextRepository;
import org.springframework.session.Session;
import org.springframework.session.SessionRepository;
import org.springframework.session.jdbc.JdbcIndexedSessionRepository;
import org.springframework.test.web.servlet.MockMvc;
import org.springframework.test.web.servlet.request.MockHttpServletRequestBuilder;

import static org.assertj.core.api.Assertions.assertThat;
import static org.springframework.test.web.servlet.request.MockMvcRequestBuilders.*;
import static org.springframework.test.web.servlet.result.MockMvcResultMatchers.*;

@SpringBootTest(properties = {
        "spring.datasource.url=jdbc:h2:mem:classroom-https;DB_CLOSE_DELAY=-1",
        "DATAFORGE_PUBLIC_HTTPS_ORIGIN=https://192.0.2.15", "dataforge.admin.username=admin",
        "dataforge.admin.password=secure-session-fixture", "dataforge.homework.scheduling-enabled=false"
})
@AutoConfigureMockMvc
class PublicHttpsIntegrationTest {
    private static final String LOGIN = """
            {"username":"admin","password":"secure-session-fixture"}
            """;
    @Autowired MockMvc http;
    @Autowired JdbcIndexedSessionRepository sessions;
    @Autowired ClassroomService classroom;
    @Autowired ObjectMapper json;

    @Test void publicHttpSurvivesAndSensitiveRequestsUseTheFixedHttpsOrigin() throws Exception {
        http.perform(get("/tools.html")).andExpect(status().isOk());
        http.perform(get("/api/auth/transport")).andExpect(status().isOk())
                .andExpect(jsonPath("$.httpsOrigin").value("https://192.0.2.15"));
        http.perform(get("/classroom.html").header("Host", "evil.invalid").header("X-Forwarded-Proto", "https")
                        .header("X-Forwarded-Host", "evil.invalid"))
                .andExpect(status().isFound()).andExpect(redirectedUrl("https://192.0.2.15/classroom.html"));
        http.perform(get("/tools.html").param("auth", "login").param("next", "/classroom.html"))
                .andExpect(status().isFound()).andExpect(redirectedUrl("https://192.0.2.15/tools.html?auth=login&next=%2Fclassroom.html"));
        http.perform(post("/api/auth/login").header("X-Forwarded-Proto", "https").contentType(MediaType.APPLICATION_JSON).content(LOGIN))
                .andExpect(status().isForbidden()).andExpect(header().doesNotExist(HttpHeaders.SET_COOKIE));
        http.perform(post("/api/auth/register").contentType(MediaType.APPLICATION_JSON).content(LOGIN))
                .andExpect(status().isForbidden());
        http.perform(put("/api/auth/password").contentType(MediaType.APPLICATION_JSON).content(LOGIN))
                .andExpect(status().isForbidden());
        http.perform(get("/api/auth/transport").secure(true).with(request -> { request.setServerName("evil.invalid"); return request; }))
                .andExpect(status().is(421));

        var response = http.perform(get("/api/auth/csrf")).andExpect(status().isOk()).andReturn().getResponse();
        String anonymous = response.getHeader(HttpHeaders.SET_COOKIE);
        assertThat(anonymous).startsWith(PublicHttps.PUBLIC_COOKIE + "=").doesNotContain("; Secure");
        Cookie publicSession = cookie(PublicHttps.PUBLIC_COOKIE, anonymous);
        var csrf = json.readTree(response.getContentAsByteArray());
        http.perform(post("/api/tools/typing/rooms/missing/join").cookie(publicSession)
                        .header(csrf.get("headerName").asText(), csrf.get("token").asText())
                        .contentType(MediaType.APPLICATION_JSON).content("{}"))
                .andExpect(status().isBadRequest());
    }

    @Test void legacySessionsRequireFreshHttpsLoginAndNewSessionsCannotCrossToHttp() throws Exception {
        String legacyCookie = Base64.getEncoder().encodeToString(legacySession(sessions).getBytes(StandardCharsets.UTF_8));
        http.perform(https(get("/api/auth/me")).cookie(new Cookie("DATAFORGE_SESSION", legacyCookie)))
                .andExpect(status().isUnauthorized());
        http.perform(https(get("/api/classroom/rooms")).cookie(new Cookie(PublicHttps.SESSION_COOKIE, legacyCookie)))
                .andExpect(status().isUnauthorized());

        var login = http.perform(https(post("/api/auth/login")).contentType(MediaType.APPLICATION_JSON).content(LOGIN)
                        .cookie(new Cookie(PublicHttps.SESSION_COOKIE, legacyCookie)))
                .andExpect(status().isOk()).andReturn().getResponse();
        String setCookie = login.getHeader(HttpHeaders.SET_COOKIE);
        assertThat(setCookie).startsWith(PublicHttps.SESSION_COOKIE + "=")
                .contains("Path=/", "Max-Age=604800", "Secure", "HttpOnly", "SameSite=Lax").doesNotContain("Domain=", legacyCookie);
        Cookie session = cookie(PublicHttps.SESSION_COOKIE, setCookie);
        http.perform(get("/api/auth/me").cookie(session)).andExpect(status().isUnauthorized());
        http.perform(https(get("/api/classroom/rooms")).cookie(session)).andExpect(status().isOk())
                .andExpect(header().doesNotExist("Strict-Transport-Security"));
        http.perform(get("/api/classroom/rooms").cookie(session)).andExpect(status().isUnauthorized());

        String room = classroom.create("HTTPS 教室", 1);
        String path = "/api/admin/classrooms/" + room + "/policy";
        String policy = """
                {"apps":{"mode":"OFF","entries":[]},"web":{"mode":"BLOCK","entries":["games.example"]}}
                """;
        http.perform(https(put(path)).cookie(session).contentType(MediaType.APPLICATION_JSON).content(policy))
                .andExpect(status().isForbidden());
        var csrf = json.readTree(http.perform(https(get("/api/auth/csrf")).cookie(session))
                .andExpect(status().isOk()).andReturn().getResponse().getContentAsByteArray());
        http.perform(put(path).cookie(session).header(csrf.get("headerName").asText(), csrf.get("token").asText())
                        .contentType(MediaType.APPLICATION_JSON).content(policy)).andExpect(status().isForbidden());
        http.perform(https(put(path)).cookie(session).header(csrf.get("headerName").asText(), csrf.get("token").asText())
                        .contentType(MediaType.APPLICATION_JSON).content(policy)).andExpect(status().isNoContent());
    }

    private static MockHttpServletRequestBuilder https(MockHttpServletRequestBuilder path) {
        return path.secure(true).with(request -> { request.setServerName("192.0.2.15"); return request; });
    }

    private static Cookie cookie(String name, String header) {
        return new Cookie(name, header.split(";", 2)[0].split("=", 2)[1]);
    }

    private static <S extends Session> String legacySession(SessionRepository<S> repository) {
        S session = repository.createSession();
        var auth = UsernamePasswordAuthenticationToken.authenticated("admin", "fixture", AuthorityUtils.createAuthorityList("ROLE_ADMIN"));
        session.setAttribute(HttpSessionSecurityContextRepository.SPRING_SECURITY_CONTEXT_KEY, new SecurityContextImpl(auth));
        repository.save(session);
        return session.getId();
    }
}
