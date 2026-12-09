// Dye colours drawn from the app's cyan / blue / violet spatial palette.
const HUES = [0.52, 0.56, 0.6, 0.66, 0.74];

export function hsvToRgb(h: number, s: number, v: number): [number, number, number] {
  const i = Math.floor(h * 6), f = h * 6 - i;
  const p = v * (1 - s), q = v * (1 - f * s), t = v * (1 - (1 - f) * s);
  switch (i % 6) {
    case 0: return [v, t, p];
    case 1: return [q, v, p];
    case 2: return [p, v, t];
    case 3: return [p, q, v];
    case 4: return [t, p, v];
    default: return [v, p, q];
  }
}

export function nextColor(strength = 0.18): [number, number, number] {
  const h = HUES[Math.floor(Math.random() * HUES.length)] ?? 0.56;
  const [r, g, b] = hsvToRgb(h + (Math.random() - 0.5) * 0.04, 0.85, 1);
  return [r * strength, g * strength, b * strength];
}
