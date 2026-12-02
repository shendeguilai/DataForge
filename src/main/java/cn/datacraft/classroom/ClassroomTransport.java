package cn.datacraft.classroom;

import jakarta.servlet.http.*;
import java.util.Set;
import org.springframework.context.annotation.Configuration;
import org.springframework.core.env.*;
import org.springframework.web.servlet.*;
import org.springframework.web.servlet.config.annotation.*;

@Configuration
class ClassroomTransport implements WebMvcConfigurer {
    private static final Set<String> LOOPBACK = Set.of("localhost", "127.0.0.1", "::1", "[::1]", "0:0:0:0:0:0:0:1");
    private final boolean production;
    ClassroomTransport(Environment env) { production = env.acceptsProfiles(Profiles.of("prod")); }

    @Override public void addInterceptors(InterceptorRegistry registry) {
        registry.addInterceptor(new HandlerInterceptor() {
            @Override public boolean preHandle(HttpServletRequest req, HttpServletResponse res, Object handler) throws Exception {
                res.setHeader("Cache-Control", "no-store, private");
                res.setHeader("Referrer-Policy", "no-referrer");
                if (req.getRequestURI().endsWith("/classroom-share.html")) {
                    res.setHeader("Permissions-Policy", "display-capture=(self), camera=(), microphone=()");
                    res.setHeader("Content-Security-Policy", "default-src 'self'; media-src 'self' blob:; "
                            + "img-src 'self' blob: data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'");
                }
                boolean local = !production && LOOPBACK.contains(req.getServerName()) && LOOPBACK.contains(req.getRemoteAddr());
                if (req.isSecure() || local) return true;
                res.sendError(403, "教室功能需要 HTTPS");
                return false;
            }
        }).addPathPatterns("/api/classroom/**", "/api/admin/classrooms", "/api/admin/classrooms/**",
                "/classroom.html", "/classroom-share.html");
    }
}
