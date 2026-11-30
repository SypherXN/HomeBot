import { DateTime } from "luxon";

/**
 * Convert a UTC ISO Z string to `yyyy-MM-ddTHH:mm`, the wall-time form PATCH reads in the row's
 * zone. The space form (`yyyy-MM-dd HH:mm`) is replayed by the server as already-UTC.
 */
export function utcIsoZToWallStorage(isoZ: string, zone: string): string {
  const dt = DateTime.fromISO(isoZ, { zone: "utc" }).setZone(zone);
  return dt.isValid ? dt.toFormat("yyyy-MM-dd'T'HH:mm") : isoZ;
}
