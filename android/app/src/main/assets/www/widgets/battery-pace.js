// How long the phone's battery lasts, or until it is full (#644), from the pace of the last hour. The phone tells whole
// percents only, so the pace is measured between the moments the level changed, and only between changes seen as they
// happened: a level read after a gap (the panel was closed) may have changed at any time in it.
const WINDOW = 60 * 60_000; // the pace of the last hour
const GAP = 2 * 60_000;     // readings further apart than this don't tell when the level changed
const WAIT = 60 * 60_000;   // no word on the time after this long: the battery stands still, there is nothing to calculate
const NEED = 3;             // changes, so two whole percents

/** The record after one more reading ({ level, plugged }); the old one comes back when nothing changed. */
export function batteryStep(rec, { level, plugged }, now) {
  const on = !!plugged;
  if (!rec || !Array.isArray(rec.marks) || rec.plugged !== on || now < rec.seen || now - rec.seen > WINDOW) {
    return { plugged: on, level, since: now, seen: now, marks: [] };
  }
  if (level === rec.level) { rec.seen = now; return rec; }
  let marks = rec.marks.filter((m) => now - m.t <= WINDOW);
  const up = level > rec.level, last = marks[marks.length - 1];
  // the other way round now (a stronger charger, a game that ended): the old pace says nothing any more
  if (last && last.up !== up) marks = [];
  if (now - rec.seen <= GAP) marks.push({ t: now, level, up });
  return { ...rec, level, seen: now, marks };
}

/**
 * What to say: { kind, ms } with kind "left" (on battery), "full" (charging) or "drain" (plugged in and still losing),
 * { kind: "wait" } while there is too little to go by, or null when there is nothing to say.
 */
export function batteryTime(rec, now) {
  if (!rec || (rec.plugged && rec.level >= 100)) return null;
  const marks = rec.marks.filter((m) => now - m.t <= WINDOW);
  if (marks.length < NEED) return now - rec.since < WAIT ? { kind: 'wait' } : null;
  const a = marks[0], b = marks[marks.length - 1];
  const pace = Math.abs(b.level - a.level) / (b.t - a.t); // percents a millisecond
  if (!(pace > 0) || (now - b.t) * pace > 3) return null; // stands still by now (a phone that stops charging at 80 %)
  if (!rec.plugged && b.up) return null;
  // a level that just fell to 40 is still almost 41
  const ms = Math.max(0, (b.up ? 100 - b.level : b.level + 1) / pace - (now - b.t));
  return { kind: b.up ? 'full' : rec.plugged ? 'drain' : 'left', ms };
}
