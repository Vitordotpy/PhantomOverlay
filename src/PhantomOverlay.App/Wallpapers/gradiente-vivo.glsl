// Gradiente vivo: exemplo de papel de parede do PhantomOverlay (feito para o app, licença MIT, como o resto do código).
// Manchas de cor que flutuam devagar. Leve: poucas contas por pixel.

float grain(vec2 p) {
    return fract(sin(dot(p, vec2(12.9898, 78.233))) * 43758.5453);
}

void mainImage(out vec4 fragColor, in vec2 fragCoord) {
    vec2 uv = (fragCoord - 0.5 * iResolution.xy) / iResolution.y;
    float t = iTime * 0.12;

    vec2 p[4];
    p[0] = 0.65 * vec2(sin(t * 1.10), cos(t * 0.90));
    p[1] = 0.65 * vec2(cos(t * 0.70 + 1.0), sin(t * 1.30 + 2.0));
    p[2] = 0.65 * vec2(sin(t * 0.50 + 4.0), sin(t * 0.80 + 1.0));
    p[3] = 0.65 * vec2(cos(t * 1.20 + 3.0), cos(t * 0.60 + 5.0));
    vec3 c[4];
    c[0] = vec3(0.95, 0.36, 0.48);
    c[1] = vec3(0.26, 0.45, 0.96);
    c[2] = vec3(0.30, 0.88, 0.76);
    c[3] = vec3(0.99, 0.74, 0.32);

    vec3 col = vec3(0.0);
    float total = 0.0;
    for (int i = 0; i < 4; i++) {
        vec2 d = uv - p[i];
        float w = 1.0 / (dot(d, d) + 0.03);
        w *= w;
        col += c[i] * w;
        total += w;
    }
    col /= total;

    // Vinheta suave e um grão bem leve (evita faixas no degradê).
    col *= 1.0 - 0.35 * dot(uv * 0.8, uv * 0.8);
    col += (grain(fragCoord + fract(iTime)) - 0.5) / 255.0 * 2.0;

    fragColor = vec4(col, 1.0);
}
