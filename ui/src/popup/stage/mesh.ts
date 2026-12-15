export type Sdf = (x: number, y: number, z: number) => number;
export type Vec3 = [number, number, number];
export type Finish = (x: number, y: number, z: number) => Vec3;
type Visit = (i: number, j: number, k: number) => void;
export type Mesh = { vertices: Float32Array; indices: Uint32Array };

export const STRIDE = 11;
const BLOCK = 4;
const AO_STEPS = [0.7, 2.2, 5.5];

const occlusion = (
  sdf: Sdf,
  x: number,
  y: number,
  z: number,
  nx: number,
  ny: number,
  nz: number,
): number => {
  let hidden = 0;
  let weight = 0.5;
  for (const h of AO_STEPS) {
    const d = sdf(x + nx * h, y + ny * h, z + nz * h);
    hidden += weight * Math.max(0, 1 - Math.max(d, 0) / h);
    weight *= 0.7;
  }

  return Math.max(0, 1 - hidden * 0.82);
};

export const createMesh = (o: {
  sdf: Sdf;
  finish: Finish;
  min: Vec3;
  max: Vec3;
  cell: number;
  around?: Sdf;
}): Mesh => {
  const { sdf, finish, min, max, cell, around } = o;
  const nx = Math.ceil((max[0] - min[0]) / cell) + 1;
  const ny = Math.ceil((max[1] - min[1]) / cell) + 1;
  const nz = Math.ceil((max[2] - min[2]) / cell) + 1;
  const field = new Float32Array(nx * ny * nz);
  const at = (i: number, j: number, k: number): number =>
    i + nx * (j + ny * k);

  const row = (j: number, k: number, from: number, to: number): void => {
    for (let i = from; i < to; i++) {
      field[at(i, j, k)] = sdf(
        min[0] + i * cell,
        min[1] + j * cell,
        min[2] + k * cell,
      );
    }
  };
  const fill = (
    i0: number,
    j0: number,
    k0: number,
    value: number | null,
  ): void => {
    const i1 = Math.min(i0 + BLOCK, nx);
    for (let k = k0; k < Math.min(k0 + BLOCK, nz); k++) {
      for (let j = j0; j < Math.min(j0 + BLOCK, ny); j++) {
        if (value === null) {
          row(j, k, i0, i1);
        } else {
          field.fill(value, at(i0, j, k), at(i1, j, k));
        }
      }
    }
  };

  const far = BLOCK * cell * 1.2;
  const near: Vec3[] = [];
  for (let k0 = 0; k0 < nz; k0 += BLOCK) {
    for (let j0 = 0; j0 < ny; j0 += BLOCK) {
      for (let i0 = 0; i0 < nx; i0 += BLOCK) {
        const mid = sdf(
          min[0] + (i0 + BLOCK / 2) * cell,
          min[1] + (j0 + BLOCK / 2) * cell,
          min[2] + (k0 + BLOCK / 2) * cell,
        );
        const close = Math.abs(mid) <= far;
        if (close) {
          near.push([i0, j0, k0]);
        }
        fill(i0, j0, k0, close ? null : mid);
      }
    }
  }
  const cells = (from: number, visit: Visit): void => {
    for (const [i0, j0, k0] of near) {
      for (let k = Math.max(k0, from); k < Math.min(k0 + BLOCK, nz - 1); k++) {
        for (
          let j = Math.max(j0, from);
          j < Math.min(j0 + BLOCK, ny - 1);
          j++
        ) {
          for (
            let i = Math.max(i0, from);
            i < Math.min(i0 + BLOCK, nx - 1);
            i++
          ) {
            visit(i, j, k);
          }
        }
      }
    }
  };

  const ids = new Int32Array(nx * ny * nz).fill(-1);
  const vertices: number[] = [];
  const indices: number[] = [];
  let count = 0;
  const e = 0.04;
  cells(0, (i, j, k) => {
    let inside = 0;
    for (let c = 0; c < 8; c++) {
      if (field[at(i + (c & 1), j + ((c >> 1) & 1), k + (c >> 2))] < 0) {
        inside++;
      }
    }
    if (inside === 0 || inside === 8) {
      return;
    }
    let sx = 0;
    let sy = 0;
    let sz = 0;
    let crossings = 0;
    for (let c = 0; c < 8; c++) {
      for (let axis = 0; axis < 3; axis++) {
        const other = c | (1 << axis);
        if (other === c) {
          continue;
        }
        const a = field[at(i + (c & 1), j + ((c >> 1) & 1), k + (c >> 2))];
        const b =
          field[
            at(i + (other & 1), j + ((other >> 1) & 1), k + (other >> 2))
          ];
        if (a < 0 === b < 0) {
          continue;
        }
        const t = a / (a - b);
        sx += (c & 1) + (axis === 0 ? t : 0);
        sy += ((c >> 1) & 1) + (axis === 1 ? t : 0);
        sz += (c >> 2) + (axis === 2 ? t : 0);
        crossings++;
      }
    }
    let x = min[0] + (i + sx / crossings) * cell;
    let y = min[1] + (j + sy / crossings) * cell;
    let z = min[2] + (k + sz / crossings) * cell;
    let gx = 0;
    let gy = 1;
    let gz = 0;
    for (let pass = 0; pass < 2; pass++) {
      const a = sdf(x + e, y - e, z - e);
      const b = sdf(x - e, y - e, z + e);
      const c = sdf(x - e, y + e, z - e);
      const d = sdf(x + e, y + e, z + e);
      gx = a - b - c + d;
      gy = c + d - a - b;
      gz = b + d - a - c;
      const length = Math.sqrt(gx * gx + gy * gy + gz * gz) || 1;
      gx /= length;
      gy /= length;
      gz /= length;
      if (pass === 0) {
        const off = (a + b + c + d) / 4;
        x -= gx * off;
        y -= gy * off;
        z -= gz * off;
      }
    }
    const own = occlusion(sdf, x, y, z, gx, gy, gz);
    const seated = around
      ? Math.min(own, occlusion(around, x, y, z, gx, gy, gz))
      : own;
    const look = finish(x, y, z);
    vertices.push(
      x, y, z, gx, gy, gz, look[0], look[1], look[2], own, seated,
    );
    ids[at(i, j, k)] = count++;
  });

  const quad = (a: number, b: number, c: number, d: number): void => {
    if (a >= 0 && b >= 0 && c >= 0 && d >= 0) {
      indices.push(a, b, c, a, c, d);
    }
  };
  cells(1, (i, j, k) => {
    const here = field[at(i, j, k)] < 0;
    if (here !== field[at(i + 1, j, k)] < 0) {
      quad(
        ids[at(i, j - 1, k - 1)],
        ids[at(i, j, k - 1)],
        ids[at(i, j, k)],
        ids[at(i, j - 1, k)],
      );
    }
    if (here !== field[at(i, j + 1, k)] < 0) {
      quad(
        ids[at(i - 1, j, k - 1)],
        ids[at(i, j, k - 1)],
        ids[at(i, j, k)],
        ids[at(i - 1, j, k)],
      );
    }
    if (here !== field[at(i, j, k + 1)] < 0) {
      quad(
        ids[at(i - 1, j - 1, k)],
        ids[at(i, j - 1, k)],
        ids[at(i, j, k)],
        ids[at(i - 1, j, k)],
      );
    }
  });

  return {
    vertices: new Float32Array(vertices),
    indices: new Uint32Array(indices),
  };
};
