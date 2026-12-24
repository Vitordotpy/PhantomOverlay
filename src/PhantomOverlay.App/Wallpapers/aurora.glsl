// Aurora: exemplo de papel de parede do PhantomOverlay (feito para o app, licença MIT, como o resto do código).
// Formato: void mainImage(out vec4 cor, in vec2 pixel), com iTime, iResolution, iMouse, iFrame e iDate. GLSL ES 3.00.

float hash(vec2 p) {
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

float noise(vec2 p) {
    vec2 i = floor(p), f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);
    return mix(mix(hash(i), hash(i + vec2(1.0, 0.0)), u.x),
               mix(hash(i + vec2(0.0, 1.0)), hash(i + vec2(1.0, 1.0)), u.x), u.y);
}

float fbm(vec2 p) {
    float v = 0.0, a = 0.5;
    for (int i = 0; i < 4; i++) {
        v += a * noise(p);
        p *= 2.03;
        a *= 0.5;
    }
    return v;
}

void mainImage(out vec4 fragColor, in vec2 fragCoord) {
    vec2 uv = fragCoord / iResolution.xy;
    float t = iTime * 0.05;

    // Céu da noite com estrelas que piscam devagar.
    vec3 col = mix(vec3(0.01, 0.02, 0.06), vec3(0.03, 0.06, 0.16), uv.y);
    float s = hash(floor(fragCoord / 2.0));
    col += step(0.997, s) * (0.55 + 0.45 * sin(iTime * 1.5 + s * 100.0)) * smoothstep(0.25, 0.9, uv.y);

    // Três cortinas de luz.
    for (int i = 0; i < 3; i++) {
        float fi = float(i);
        float x = uv.x * (1.4 + fi * 0.35) + t * (1.0 + fi * 0.3);
        float band = 0.56 + 0.11 * fi + 0.16 * (fbm(vec2(x, fi * 3.1 + t)) - 0.5);
        float d = uv.y - band;
        float curtain = exp(-d * d * 110.0) * smoothstep(-0.28, 0.04, d);
        float rays = fbm(vec2(uv.x * 16.0 + fi * 7.0, t * 4.0));
        vec3 tint = mix(vec3(0.15, 1.0, 0.6), vec3(0.55, 0.3, 1.0), clamp(fi / 2.0 + 0.3 * sin(t * 3.0 + fi), 0.0, 1.0));
        col += tint * curtain * (0.35 + 0.85 * rays) * 0.6;
    }

    // Morros no horizonte.
    float hill = 0.11 + 0.06 * fbm(vec2(uv.x * 3.0, 1.7));
    col = mix(col, vec3(0.004, 0.008, 0.016), 1.0 - smoothstep(hill - 0.004, hill + 0.004, uv.y));

    fragColor = vec4(col, 1.0);
}
