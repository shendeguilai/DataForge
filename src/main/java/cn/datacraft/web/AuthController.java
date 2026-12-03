package cn.datacraft.web;

import cn.datacraft.config.PublicHttps;
import cn.datacraft.user.*;
import org.springframework.http.HttpStatus;
import org.springframework.security.authentication.*;
import org.springframework.security.core.*;
import org.springframework.security.core.context.*;
import org.springframework.security.web.context.HttpSessionSecurityContextRepository;
import org.springframework.web.bind.annotation.*;

import jakarta.servlet.http.*;
import jakarta.validation.Valid;
import jakarta.validation.constraints.NotBlank;
import java.util.LinkedHashMap;
import java.util.Map;

@RestController
@RequestMapping("/api/auth")
public class AuthController {
    private final UserService users;
    private final AuthenticationManager authenticationManager;
    private final PublicHttps publicHttps;
    public AuthController(UserService users, AuthenticationManager authenticationManager, PublicHttps publicHttps) {
        this.users = users;
        this.authenticationManager = authenticationManager;
        this.publicHttps = publicHttps;
    }

    @PostMapping("/register")
    @ResponseStatus(HttpStatus.CREATED)
    public Map<String, Object> register(@Valid @RequestBody RegisterRequest request, HttpServletRequest servletRequest, HttpServletResponse response) {
        users.register(request.username, request.password, request.inviteCode);
        return authenticate(request.username, request.password, servletRequest, response);
    }

    @PostMapping("/login")
    public Map<String, Object> login(@Valid @RequestBody LoginRequest request, HttpServletRequest servletRequest, HttpServletResponse response) {
        return authenticate(request.username, request.password, servletRequest, response);
    }

    private Map<String, Object> authenticate(String username, String password, HttpServletRequest request, HttpServletResponse response) {
        Authentication auth = authenticationManager.authenticate(new UsernamePasswordAuthenticationToken(username, password));
        SecurityContext context = SecurityContextHolder.createEmptyContext();
        context.setAuthentication(auth);
        SecurityContextHolder.setContext(context);
        request.getSession(true);
        request.changeSessionId();
        publicHttps.markLogin(request);
        new HttpSessionSecurityContextRepository().saveContext(context, request, response);
        return view(users.requireByUsername(auth.getName()));
    }

    @GetMapping("/me")
    public Map<String, Object> me(Authentication auth) {
        if (auth == null || !auth.isAuthenticated()) throw new BadCredentialsException("尚未登录");
        return view(users.requireByUsername(auth.getName()));
    }
    @GetMapping("/csrf") public Map<String,String> csrf(org.springframework.security.web.csrf.CsrfToken token) {
        return Map.of("token",token.getToken(),"headerName",token.getHeaderName());
    }

    @GetMapping("/transport")
    public Map<String, String> transport(HttpServletResponse response) {
        response.setHeader("Cache-Control", "no-store");
        String origin = publicHttps.origin();
        return origin == null ? Map.of() : Map.of("httpsOrigin", origin);
    }

    @PutMapping("/password")
    @ResponseStatus(HttpStatus.NO_CONTENT)
    public void changePassword(@Valid @RequestBody ChangePasswordRequest request, Authentication auth,
                               HttpServletRequest servletRequest, HttpServletResponse response) {
        users.changePassword(auth.getName(), request.currentPassword, request.newPassword);
        HttpSession session = servletRequest.getSession(false);
        if (session != null) session.invalidate();
        authenticate(auth.getName(), request.newPassword, servletRequest, response);
    }

    @PostMapping("/logout")
    @ResponseStatus(HttpStatus.NO_CONTENT)
    public void logout(HttpServletRequest request) {
        HttpSession session = request.getSession(false);
        if (session != null) session.invalidate();
        SecurityContextHolder.clearContext();
    }

    private Map<String, Object> view(UserAccount user) {
        Map<String, Object> result = new LinkedHashMap<>();
        result.put("id", user.getId()); result.put("username", user.getUsername()); result.put("role", user.getRole());
        return result;
    }
    public static class LoginRequest { @NotBlank public String username; @NotBlank public String password; }
    public static class RegisterRequest extends LoginRequest { @NotBlank public String inviteCode; }
    public static class ChangePasswordRequest { @NotBlank public String currentPassword; @NotBlank public String newPassword; }
}
