package cn.datacraft.config;

import jakarta.servlet.*;
import jakarta.servlet.http.*;
import java.io.IOException;
import java.net.URI;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.time.Duration;
import java.util.*;
import org.springframework.boot.autoconfigure.condition.ConditionalOnWebApplication;
import org.springframework.boot.autoconfigure.web.ServerProperties;
import org.springframework.context.annotation.*;
import org.springframework.core.env.Environment;
import org.springframework.core.type.AnnotatedTypeMetadata;
import org.springframework.security.core.context.SecurityContextHolder;
import org.springframework.session.web.http.*;
import org.springframework.web.filter.OncePerRequestFilter;

@Configuration(proxyBeanMethods = false)
public class PublicHttps {
    static final String SESSION_COOKIE = "__Host-DataForge-Session";
    static final String PUBLIC_COOKIE = "DATAFORGE_PUBLIC_SESSION";
    private static final String SECURE_LOGIN = PublicHttps.class.getName() + ".SECURE_LOGIN";
    private static final Set<String> CREDENTIAL_PATHS = Set.of("/api/auth/login", "/api/auth/register", "/api/auth/password");
    private static final Set<String> PROTECTED_PAGES = Set.of("/classroom.html", "/admin.html");
    private final String origin;
    private final String host;

    PublicHttps(Environment env) {
        String configured = configuredOrigin(env);
        if (configured.isEmpty()) {
            origin = null;
            host = null;
            return;
        }
        URI uri = URI.create(configured);
        if (!"https".equals(uri.getScheme()) || uri.getHost() == null || uri.getRawUserInfo() != null
                || uri.getPort() == 0 || uri.getPort() > 65535 || uri.getRawQuery() != null || uri.getRawFragment() != null
                || !Set.of("", "/").contains(uri.getRawPath()))
            throw new IllegalArgumentException("DATAFORGE_PUBLIC_HTTPS_ORIGIN 必须是 HTTPS 根地址");
        origin = "https://" + uri.getRawAuthority();
        host = uri.getHost();
    }

    private static String configuredOrigin(Environment env) {
        return env.getProperty("dataforge.public-https-origin", env.getProperty("DATAFORGE_PUBLIC_HTTPS_ORIGIN", "")).strip();
    }

    public String origin() { return origin; }

    public void markLogin(HttpServletRequest request) {
        if (origin != null && request.isSecure()) request.getSession().setAttribute(SECURE_LOGIN, true);
    }

    OncePerRequestFilter transportFilter() {
        return new OncePerRequestFilter() {
            @Override protected void doFilterInternal(HttpServletRequest request, HttpServletResponse response, FilterChain chain)
                    throws ServletException, IOException {
                if (request.isSecure() && !host.equalsIgnoreCase(request.getServerName())) {
                    response.sendError(421, "请使用配置的 HTTPS 入口");
                    return;
                }
                if (!request.isSecure()) {
                    String path = request.getRequestURI().substring(request.getContextPath().length());
                    if (CREDENTIAL_PATHS.contains(path)) {
                        response.setHeader("Cache-Control", "no-store");
                        response.sendError(HttpServletResponse.SC_FORBIDDEN, "账号登录需要 HTTPS");
                        return;
                    }
                    if (Set.of("GET", "HEAD").contains(request.getMethod())) {
                        String target = securePage(request, path);
                        if (target != null) {
                            response.setHeader("Cache-Control", "no-store");
                            response.setStatus(HttpServletResponse.SC_FOUND);
                            response.setHeader("Location", origin + target);
                            return;
                        }
                    }
                }
                HttpSession session = request.isSecure() ? request.getSession(false) : null;
                // An ID minted on HTTP may be replayed in a manually crafted HTTPS cookie.
                if (session == null || !Boolean.TRUE.equals(session.getAttribute(SECURE_LOGIN)))
                    SecurityContextHolder.clearContext();
                chain.doFilter(request, response);
            }
        };
    }

    private static String securePage(HttpServletRequest request, String path) {
        if (PROTECTED_PAGES.contains(path)) return path;
        if (!path.equals("/tools.html")) return null;
        String auth = request.getParameter("auth");
        if (!"login".equals(auth) && !"register".equals(auth)) return null;
        String next = request.getParameter("next");
        return path + "?auth=" + auth + (next == null ? "" : "&next=" + URLEncoder.encode(next, StandardCharsets.UTF_8));
    }

    @Bean
    @ConditionalOnWebApplication(type = ConditionalOnWebApplication.Type.SERVLET)
    @Conditional(Enabled.class)
    CookieSerializer httpsSessionCookie(ServerProperties properties) {
        DefaultCookieSerializer secured = cookie(SESSION_COOKIE, true);
        DefaultCookieSerializer anonymous = cookie(PUBLIC_COOKIE, false);
        Duration maxAge = properties.getServlet().getSession().getCookie().getMaxAge();
        if (maxAge != null) secured.setCookieMaxAge(Math.toIntExact(maxAge.getSeconds()));
        return new CookieSerializer() {
            @Override public List<String> readCookieValues(HttpServletRequest request) {
                return (request.isSecure() ? secured : anonymous).readCookieValues(request);
            }
            @Override public void writeCookieValue(CookieValue value) {
                (value.getRequest().isSecure() ? secured : anonymous).writeCookieValue(value);
            }
        };
    }

    private static DefaultCookieSerializer cookie(String name, boolean secure) {
        DefaultCookieSerializer cookie = new DefaultCookieSerializer();
        cookie.setCookieName(name);
        cookie.setCookiePath("/");
        cookie.setUseSecureCookie(secure);
        cookie.setUseHttpOnlyCookie(true);
        cookie.setSameSite("Lax");
        return cookie;
    }

    static class Enabled implements Condition {
        @Override public boolean matches(ConditionContext context, AnnotatedTypeMetadata metadata) {
            return !configuredOrigin(context.getEnvironment()).isEmpty();
        }
    }
}
