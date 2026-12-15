import type { Art } from '../../protocol';
import { createMesh } from './mesh';
import type { Finish, Mesh, Sdf, Vec3 } from './mesh';

export type StageArt = Exclude<Art, 'max'>;

type Shape = {
  half: Vec3;
  corner: number;
  side: number;
  seam: number;
  stem: number;
  stemRadius: number;
  tip: boolean;
  seat: Vec3;
  seatTurn: number;
  seatTilt: number;
};

export type Model = {
  base: Mesh;
  lid: Mesh;
  bud: Mesh;
  light: Mesh;
  half: Vec3;
  hinge: [number, number];
  lightAt: Vec3;
  seat: Vec3;
  seatTurn: number;
  seatTilt: number;
  budLift: number;
};

const SHAPES: Record<StageArt, Shape> = {
  pro: {
    half: [30.3, 22.6, 10.85],
    corner: 19.5,
    side: 9.6,
    seam: 7.6,
    stem: 21.5,
    stemRadius: 2.8,
    tip: true,
    seat: [16.6, 10.2, 0],
    seatTurn: -0.55,
    seatTilt: -0.06,
  },
  airpods4: {
    half: [25.1, 23.1, 10.6],
    corner: 18.5,
    side: 9.4,
    seam: 7.4,
    stem: 20.5,
    stemRadius: 2.8,
    tip: false,
    seat: [13.4, 10.4, 0],
    seatTurn: -0.5,
    seatTilt: -0.06,
  },
  airpods: {
    half: [22.2, 26.8, 10.7],
    corner: 16,
    side: 9.4,
    seam: 9.4,
    stem: 32,
    stemRadius: 2.5,
    tip: false,
    seat: [11.6, 12.4, 0],
    seatTurn: -0.5,
    seatTilt: 0,
  },
};

const { abs, max, min, sqrt } = Math;

const smin = (a: number, b: number, k: number): number => {
  const h = max(k - abs(a - b), 0) / k;

  return min(a, b) - h * h * k * 0.25;
};
const smax = (a: number, b: number, k: number): number => -smin(-a, -b, k);
const smoothstep = (a: number, b: number, v: number): number => {
  const t = max(0, min(1, (v - a) / (b - a)));

  return t * t * (3 - 2 * t);
};
const unit = (v: Vec3): Vec3 => {
  const l = sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);

  return [v[0] / l, v[1] / l, v[2] / l];
};

const ellipsoid = (
  x: number,
  y: number,
  z: number,
  rx: number,
  ry: number,
  rz: number,
): number => {
  const ax = x / rx;
  const ay = y / ry;
  const az = z / rz;
  const k0 = sqrt(ax * ax + ay * ay + az * az);
  const bx = ax / rx;
  const by = ay / ry;
  const bz = az / rz;
  const k1 = sqrt(bx * bx + by * by + bz * bz);

  return k1 < 1e-6 ? -min(rx, ry, rz) : (k0 * (k0 - 1)) / k1;
};

const capsule = (
  x: number,
  y: number,
  z: number,
  a: Vec3,
  b: Vec3,
  r: number,
): number => {
  const dx = b[0] - a[0];
  const dy = b[1] - a[1];
  const dz = b[2] - a[2];
  const px = x - a[0];
  const py = y - a[1];
  const pz = z - a[2];
  const t = max(
    0,
    min(1, (px * dx + py * dy + pz * dz) / (dx * dx + dy * dy + dz * dz)),
  );
  const qx = px - dx * t;
  const qy = py - dy * t;
  const qz = pz - dz * t;

  return sqrt(qx * qx + qy * qy + qz * qz) - r;
};

const pebble =
  (s: Shape): Sdf =>
  (x, y, z) => {
    const dx = abs(x) - (s.half[0] - s.corner);
    const dy = abs(y) - (s.half[1] - s.corner);
    const ox = max(dx, 0);
    const oy = max(dy, 0);
    const flat = min(max(dx, dy), 0) + sqrt(ox * ox + oy * oy) - s.corner;
    const qx = flat + s.side;
    const qz = abs(z) - (s.half[2] - s.side);
    const ux = max(qx, 0);
    const uz = max(qz, 0);

    return min(max(qx, qz), 0) + sqrt(ux * ux + uz * uz) - s.side;
  };

const NOZZLE = unit([0.8, -0.14, 0.58]);
const VENT = unit([-0.42, 0.5, 0.76]);
const VENT_LONG = unit([0.5, 0.82, -0.26]);

const budShape = (s: Shape): { sdf: Sdf; finish: Finish } => {
  const foot: Vec3 = [-4.4, -s.stem + s.stemRadius, -1.6];
  const neck: Vec3 = [-2.6, -2, -1.2];
  const mouth: Vec3 = [NOZZLE[0] * 7, NOZZLE[1] * 7, NOZZLE[2] * 7];
  const along = (x: number, y: number, z: number): number =>
    x * NOZZLE[0] + y * NOZZLE[1] + z * NOZZLE[2];
  const across = (x: number, y: number, z: number, t: number): number =>
    sqrt(max(0, x * x + y * y + z * z - t * t));
  const reach = 10;
  const sdf: Sdf = (x, y, z) => {
    const head = ellipsoid(x, y, z, 8.4, 8.9, 7.8);
    const stem = capsule(x, y, z, neck, foot, s.stemRadius);
    let d = smin(head, stem, 5.5);
    const t = along(x, y, z);
    const r = across(x, y, z, t);
    if (s.tip) {
      d = smin(d, capsule(x, y, z, [0, 0, 0], mouth, 4.3), 4);
      const dome = ellipsoid(r, t - reach, 0, 6.3, 4.6, 6.3);
      d = smin(d, smax(dome, reach - 3.1 - t, 1.2), 0.5);
      d = smax(d, -ellipsoid(r, t - reach - 4.6, 0, 2.3, 2.6, 2.3), 0.8);
    } else {
      const bulge = ellipsoid(r, t - 4.4, 0, 6.6, 6.2, 6.6);
      d = smin(d, bulge, 3.5);
    }

    return d;
  };
  const finish: Finish = (x, y, z) => {
    const l = sqrt(x * x + y * y + z * z) || 1;
    const t = along(x, y, z);
    const r = across(x, y, z, t);
    const front = (x * VENT[0] + y * VENT[1] + z * VENT[2]) / l;
    const long = (x * VENT_LONG[0] + y * VENT_LONG[1] + z * VENT_LONG[2]) / l;
    const wide = sqrt(max(0, 1 - front * front - long * long));
    const ring = sqrt((long / 0.4) ** 2 + (wide / 0.17) ** 2);
    let dark =
      front > 0 && y > -6 ? 1 - smoothstep(0.8, 1.15, ring) : 0;
    if (s.tip) {
      dark = max(dark, (1 - smoothstep(1.7, 2.1, r)) * smoothstep(11.4, 12, t));
    } else {
      dark = max(dark, (1 - smoothstep(2.9, 3.3, r)) * smoothstep(8, 9, t));
    }
    const end = y + s.stem;
    const metal = end < 1.5 ? 1 - smoothstep(0.9, 1.2, end) : 0;
    const soft = s.tip ? smoothstep(reach - 3.6, reach - 3.1, t) : 0;

    return [dark, soft, metal];
  };

  return { sdf, finish };
};

const fromSeat = (s: Shape, bud: Sdf, rough: boolean): Sdf => {
  const ct = Math.cos(-s.seatTurn);
  const st = Math.sin(-s.seatTurn);
  const cr = Math.cos(-s.seatTilt);
  const sr = Math.sin(-s.seatTilt);

  return (x, y, z) => {
    const px = abs(x) - s.seat[0];
    const py = y - s.seat[1];
    const pz = z - s.seat[2];
    const ax = px * ct + pz * st;
    const az = -px * st + pz * ct;

    const bx = -(ax * cr - py * sr);
    const by = ax * sr + py * cr;
    if (!rough) {
      return bud(bx, by, az);
    }
    const ox = max(abs(bx - 2.5) - 12.5, 0);
    const oy = max(abs(by - (9 - s.stem) / 2) - (9 + s.stem) / 2, 0);
    const oz = max(abs(az - 2.5) - 11.5, 0);
    const box = ox * ox + oy * oy + oz * oz;

    return box > 4 ? sqrt(box) : bud(bx, by, az);
  };
};

const plain: Finish = () => [0, 0, 0];

const build = (s: Shape): Model => {
  const outer = pebble(s);
  const bud = budShape(s);
  const seated = fromSeat(s, bud.sdf, true);
  const hinge: [number, number] = [s.seam, -s.half[2] + 2];
  const deck = s.seam - 2.2;
  const pocket: Sdf = (x, y, z) => {
    const wide = smax(outer(x, y, z) + 1.9, deck - y, 1);

    return smin(wide, seated(x, y, z) - 0.7, 0.6);
  };
  const base: Sdf = (x, y, z) =>
    smax(smax(outer(x, y, z), y - s.seam + 0.12, 0.9), -pocket(x, y, z), 0.7);
  const lid: Sdf = (x, y, z) => {
    const shell = outer(x, y, z);

    return smax(smax(shell, s.seam + 0.12 - y, 0.9), -(shell + 1.7), 0.7);
  };
  const bar: Sdf = (x, y, z) =>
    capsule(
      x,
      y,
      z,
      [-6.5, hinge[0] - 0.4, hinge[1] + 0.3],
      [6.5, hinge[0] - 0.4, hinge[1] + 0.3],
      1.5,
    );
  const baseWithBar: Sdf = (x, y, z) => min(base(x, y, z), bar(x, y, z));
  const [w, h, d] = s.half;

  return {
    base: createMesh({
      sdf: baseWithBar,
      finish: (x, y, z) => [0, 0, bar(x, y, z) < 0.08 ? 1 : 0],
      min: [-w - 1, -h - 1, -d - 1],
      max: [w + 1, s.seam + 2.5, d + 1],
      cell: 0.66,
      around: fromSeat(s, bud.sdf, false),
    }),
    lid: createMesh({
      sdf: lid,
      finish: plain,
      min: [-w - 1, s.seam - 1.5, -d - 1],
      max: [w + 1, h + 1, d + 1],
      cell: 0.66,
    }),
    bud: createMesh({
      sdf: bud.sdf,
      finish: bud.finish,
      min: [-11, -s.stem - 1, -10.5],
      max: [17, 10.5, 16],
      cell: 0.4,
      around: (x, y, z) => {
        const cr = Math.cos(s.seatTilt);
        const sr = Math.sin(s.seatTilt);
        const ct = Math.cos(s.seatTurn);
        const st = Math.sin(s.seatTurn);
        const ax = -x * cr - y * sr;
        const py = -x * sr + y * cr;

        return baseWithBar(
          ax * ct + z * st + s.seat[0],
          py + s.seat[1],
          -ax * st + z * ct + s.seat[2],
        );
      },
    }),
    light: createMesh({
      sdf: (x, y, z) => ellipsoid(x, y, z, 0.85, 0.85, 0.3),
      finish: plain,
      min: [-1.2, -1.2, -0.6],
      max: [1.2, 1.2, 0.6],
      cell: 0.2,
    }),
    half: s.half,
    hinge,
    lightAt: [0, s.seam - 8.5, d],
    seat: s.seat,
    seatTurn: s.seatTurn,
    seatTilt: s.seatTilt,
    budLift: (s.stem - 8.9) / 2,
  };
};

const built = new Map<StageArt, Model>();

export const modelOf = (art: StageArt): Model => {
  let model = built.get(art);
  if (!model) {
    model = build(SHAPES[art]);
    built.set(art, model);
  }

  return model;
};
