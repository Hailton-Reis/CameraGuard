const fullDate = new Intl.DateTimeFormat('pt-BR', { dateStyle: 'full' });
const clock = new Intl.DateTimeFormat('pt-BR', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
const monthLabel = new Intl.DateTimeFormat('pt-BR', { month: 'long', year: 'numeric' });

export function recording(file) {
  if (file.historical) {
    const [, day, month, year] = /^ASSISTIR_DIA_(\d{2})-(\d{2})-(\d{4})\.m3u8$/.exec(file.name) ?? [];
    const date = new Date(Number(year), Number(month) - 1, Number(day));
    if (date.getDate() !== Number(day) || date.getMonth() !== Number(month) - 1 ||
        !/^[A-Za-z0-9_-]+$/.test(file.id ?? '')) return null;
    return { id: file.id, parent: file.parents[0], name: file.name, start: date.getTime(),
      captured: false, historical: true, duration: 0 };
  }
  const captured = Date.parse(file.appProperties?.recordedAt);
  const uploaded = Date.parse(file.createdTime);
  const start = Number.isFinite(captured) ? captured : uploaded;
  const declaredDuration = Number(file.appProperties?.durationSeconds);
  const duration = declaredDuration > 0 ? declaredDuration : Number(file.videoMediaMetadata?.durationMillis) / 1000;
  if (!Number.isFinite(start) || !/^[A-Za-z0-9_-]+$/.test(file.id ?? '')) return null;

  return {
    id: file.id, name: file.name || 'Vídeo do CameraGuard', start,
    captured: Number.isFinite(captured),
    duration: Number.isFinite(duration) && duration > 0 ? duration : 0,
  };
}

export function dayBounds(date) {
  const year = date.getFullYear();
  const month = date.getMonth();
  const day = date.getDate();
  return [new Date(year, month, day).getTime(), new Date(year, month, day + 1).getTime()];
}

export function recordingsOnDay(recordings, date) {
  const [start, end] = dayBounds(date);
  return recordings.filter((file) => file.start < end &&
    (file.start >= start || (file.captured && file.start + file.duration * 1000 > start)));
}

export function formatDay(date) { return fullDate.format(date); }
export function formatTime(milliseconds) { return clock.format(milliseconds); }
export function formatMonth(date) { return monthLabel.format(date); }

export function formatPosition(seconds) {
  const total = Math.max(0, Math.floor(seconds));
  const hours = Math.floor(total / 3600);
  const minutes = Math.floor(total / 60) % 60;
  const rest = total % 60;
  const parts = hours > 0 ? [hours, minutes, rest] : [minutes, rest];
  return parts.map((part) => String(part).padStart(2, '0')).join(':');
}
