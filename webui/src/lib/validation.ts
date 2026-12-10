/** Non-zero Discord snowflake string, without converting it to a JS number. */
export function validActorId(raw: string): boolean {
  return /^\+?0*[1-9]\d*$/.test(raw.trim());
}
