export interface SeedPreset {
  name: string;
  hue: number;
  swatch: string;
}

export const SEED_PRESETS: SeedPreset[] = [
  { name: "紫", hue: 262, swatch: "#6750a4" },
  { name: "蓝", hue: 217, swatch: "#0b57d0" },
  { name: "青", hue: 174, swatch: "#006a6a" },
  { name: "绿", hue: 128, swatch: "#386a20" },
  { name: "橙", hue: 28, swatch: "#9a4600" },
  { name: "粉", hue: 330, swatch: "#a63d6e" },
];

function hsl(h: number, s: number, l: number): string {
  const norm = ((h % 360) + 360) % 360;
  return `hsl(${norm} ${s}% ${l}%)`;
}

export function buildMd3Palette(hue: number, isDark: boolean): Record<string, string> {
  if (!isDark) {
    return {
      "--primary": hsl(hue, 42, 40),
      "--on-primary": "#ffffff",
      "--primary-container": hsl(hue, 72, 90),
      "--on-primary-container": hsl(hue, 65, 16),
      "--secondary-container": hsl(hue, 32, 89),
      "--on-secondary-container": hsl(hue, 25, 16),
      "--tertiary-container": hsl(hue + 62, 55, 88),
      "--on-tertiary-container": hsl(hue + 62, 45, 17),
      "--error-container": "#f9dedc",
      "--on-error-container": "#410e0b",
      "--surface": hsl(hue, 45, 98),
      "--surface-low": hsl(hue, 38, 96),
      "--surface-container": hsl(hue, 32, 93),
      "--surface-high": hsl(hue, 26, 90),
      "--on-surface": hsl(hue, 14, 11),
      "--on-surface-variant": hsl(hue, 10, 32),
      "--outline": hsl(hue, 8, 48),
      "--outline-variant": hsl(hue, 14, 82),
    };
  }
  return {
    "--primary": hsl(hue, 75, 80),
    "--on-primary": hsl(hue, 55, 20),
    "--primary-container": hsl(hue, 38, 33),
    "--on-primary-container": hsl(hue, 80, 90),
    "--secondary-container": hsl(hue, 22, 29),
    "--on-secondary-container": hsl(hue, 45, 88),
    "--tertiary-container": hsl(hue + 62, 30, 30),
    "--on-tertiary-container": hsl(hue + 62, 65, 88),
    "--error-container": "#93000a",
    "--on-error-container": "#ffdad6",
    "--surface": hsl(hue, 16, 8),
    "--surface-low": hsl(hue, 15, 11),
    "--surface-container": hsl(hue, 14, 14),
    "--surface-high": hsl(hue, 13, 18),
    "--on-surface": hsl(hue, 22, 91),
    "--on-surface-variant": hsl(hue, 14, 76),
    "--outline": hsl(hue, 10, 58),
    "--outline-variant": hsl(hue, 12, 28),
  };
}

export function applyMd3Palette(hue: number, isDark: boolean) {
  const vars = buildMd3Palette(hue, isDark);
  const root = document.documentElement;
  root.dataset.theme = isDark ? "dark" : "light";
  for (const [k, v] of Object.entries(vars)) {
    root.style.setProperty(k, v);
  }
}

export function hexToHue(hex: string): number {
  const r = parseInt(hex.slice(1, 3), 16) / 255;
  const g = parseInt(hex.slice(3, 5), 16) / 255;
  const b = parseInt(hex.slice(5, 7), 16) / 255;
  const mx = Math.max(r, g, b);
  const mn = Math.min(r, g, b);
  const d = mx - mn;
  let h = 0;
  if (d) {
    if (mx === r) h = ((g - b) / d) % 6;
    else if (mx === g) h = (b - r) / d + 2;
    else h = (r - g) / d + 4;
    h *= 60;
    if (h < 0) h += 360;
  }
  return Math.round(h);
}
