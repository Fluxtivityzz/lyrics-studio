import { useEffect, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import { player, usePlayer, usePlayhead } from '@/audio/player';
import { Waveform } from '@/audio/waveform';
import type { OverlayUnit, Peaks } from '@/audio/waveform';
import { Button, Callout, ConfirmButton } from '@/components/ui';
import { api, downloadFile, uploadWithProgress } from '@/lib/api';
import type { Job, ProjectView } from '@/lib/types';

type Span = { start_ms: number; end_ms: number };
type Display = Span & { id: string; fade_in_ms: number; fade_out_ms: number };
type Vocal = { id: string; ja: string; zh: string; start_ms: number | null; end_ms: number | null;
  status: 'confirmed' | 'review'; locked: boolean };
type Candidate = { result_id: string; model: string; audio_role: string; start_ms: number | null;
  end_ms: number | null; status: string; issues: string[]; crosscheck?: string };
type Review = { id: string; candidates: Candidate[]; onset_spread_ms: number | null; suggested: Candidate | null };
type StudioView = ProjectView & { vocal: Vocal[]; display: Display[]; review: Review[] };
type Track = 'vocal' | 'display';
const field = 'rounded-md border border-line bg-canvas px-2.5 py-1.5 text-sm';
const panel = 'rounded-card border border-line bg-surface p-4 shadow-card';
const format = (ms: number | null) => ms === null ? '—' : `${(ms / 1000).toFixed(3)} s`;
const active = (job: Job | null) => job?.status === 'queued' || job?.status === 'running';
const jsonFiles = {
  vocal_timeline: '演唱时间轴',
  subtitle_timeline: '字幕显示时间轴',
  alignment_results: '多模型对齐报告',
};

async function readStyleNames(file: File) {
  const bytes = new Uint8Array(await file.arrayBuffer());
  const encoding = bytes[0] === 0xff && bytes[1] === 0xfe ? 'utf-16le'
    : bytes[0] === 0xfe && bytes[1] === 0xff ? 'utf-16be' : 'utf-8';
  const lines = new TextDecoder(encoding).decode(bytes).split(/\r?\n/);
  const start = lines.findIndex((line) => /^\s*\[V4\+ Styles\]\s*$/i.test(line));
  if (start < 0) return [];
  const names: string[] = [];
  let column = -1;
  for (const line of lines.slice(start + 1)) {
    if (/^\s*\[/.test(line)) break;
    const [key, values] = [line.split(':', 1)[0].trim().toLowerCase(), line.slice(line.indexOf(':') + 1).split(',').map((v) => v.trim())];
    if (key === 'format') column = values.findIndex((v) => v.toLowerCase() === 'name');
    if (key === 'style' && column >= 0 && values[column]) names.push(values[column]);
  }
  return [...new Set(names)];
}

export default function Studio() {
  const [projects, setProjects] = useState<{ id: string; name: string }[]>([]);
  const [pid, setPid] = useState('');
  const [view, setView] = useState<StudioView | null>(null);
  const [error, setError] = useState('');
  const [upload, setUpload] = useState<number | null>(null);
  const [job, setJob] = useState<Job | null>(null);
  const [preset, setPreset] = useState('melband-roformer');
  const [qwen, setQwen] = useState(false);
  const [lid, setLid] = useState('');
  const [pending, setPending] = useState(false);
  const [styles, setStyles] = useState<string[]>([]);
  const [jsonFile, setJsonFile] = useState<keyof typeof jsonFiles>('alignment_results');
  const [confirmedOnly, setConfirmedOnly] = useState(false);
  const lineButtons = useRef(new Map<string, HTMLButtonElement>());
  const base = `/api/studio/${pid}`;

  async function reloadProjects() {
    const rows = await api.get<typeof projects>('/api/studio');
    setProjects(rows);
    return rows;
  }

  useEffect(() => {
    void reloadProjects().then((rows) => setPid(rows[0]?.id ?? '')).catch((e: Error) => setError(e.message));
  }, []);

  useEffect(() => {
    setView(null);
    setJob(null);
    setLid('');
    setError('');
    if (!pid) return;
    let alive = true;
    void Promise.all([api.get<StudioView>(base), api.get<Job[]>(`/api/projects/${pid}/jobs`)]).then(([data, jobs]) => {
      if (!alive) return;
      setView(data);
      setJob(jobs.find(active) ?? null);
    }).catch((e: Error) => { if (alive) setError(e.message); });
    return () => { alive = false; player.reset(); };
  }, [base, pid]);

  useEffect(() => { if (view) void player.syncAssets(view.project.id, view); }, [view]);

  useEffect(() => {
    if (!job || !active(job)) return;
    let alive = true;
    const timer = window.setTimeout(async () => {
      try {
        const next = await api.get<Job>(`/api/jobs/${job.id}`);
        if (!alive) return;
        if (!active(next)) {
          const data = await api.get<StudioView>(base);
          if (!alive) return;
          setView(data);
          if (next.error) setError(next.error);
        }
        setJob(next);
      } catch (e) {
        if (alive) { setError((e as Error).message); setJob({ ...job }); }
      }
    }, 850);
    return () => { alive = false; window.clearTimeout(timer); };
  }, [base, job]);

  async function act(action: () => Promise<void>) {
    setError('');
    setPending(true);
    try { await action(); }
    catch (e) { setError((e as Error).message); }
    finally { setPending(false); }
  }

  async function create(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const form = new FormData(e.currentTarget);
    setUpload(0);
    await act(async () => {
      const added = await uploadWithProgress<{ id: string }>('/api/studio', form, setUpload);
      await reloadProjects();
      setPid(added.id);
    });
    setUpload(null);
  }

  const selected = view?.vocal.find((r) => r.id === lid) ?? view?.vocal[0];
  const savedDisplay = view?.display.find((row) => row.id === selected?.id);
  const review = view?.review.find((row) => row.id === selected?.id);
  const vocals = !!view?.view.audio.vocals?.available;
  const busy = pending || active(job);
  const remaining = view?.vocal.filter((row) => row.status === 'review').length ?? 0;
  const suggested = view?.review.filter((row) => row.suggested).length ?? 0;
  const confirmed = (view?.vocal.length ?? 0) - remaining;
  const exportQuery = `?include_candidates=${!confirmedOnly}`;
  const currentProject = projects.find((row) => row.id === pid);

  function selectLine(id: string) {
    player.pause();
    player.setLoop(null, null);
    setLid(id);
    lineButtons.current.get(id)?.scrollIntoView?.({ block: 'nearest' });
  }

  return <main className="mx-auto max-w-[1500px] space-y-4 px-5 py-6 text-fg lg:px-8">
    <header className="flex flex-wrap items-end justify-between gap-3 border-b border-line pb-4">
      <div><h1 className="text-2xl font-semibold tracking-tight">Lyrics Studio</h1><p className="mt-1 text-sm text-muted">日语演唱会 · 中日双语字幕</p></div>
      {projects.length > 0 && <div className="flex flex-wrap items-center gap-2"><label className="flex items-center gap-2 text-sm">项目
        <select className={field} value={pid} disabled={busy} onChange={(e) => setPid(e.target.value)}>
          {projects.map((row) => <option key={row.id} value={row.id}>{row.name}</option>)}
        </select></label>
        {currentProject && <ConfirmButton key={pid} disabled={busy || !view}
          question={`删除「${currentProject.name}」及其项目内的音频副本和校对记录？无法恢复。`}
          confirmLabel="删除" keepLabel="取消" onConfirm={() => act(async () => {
            await api.del(`/api/projects/${pid}`);
            player.reset();
            setView(null);
            setPid('');
            const rows = await reloadProjects();
            setPid(rows[0]?.id ?? '');
          })}>删除项目</ConfirmButton>}
      </div>}
    </header>
    <details className={panel} open={!pid || undefined}>
      <summary className="cursor-pointer text-sm font-semibold">导入项目</summary>
      <form className="mt-4 flex flex-wrap items-end gap-4 text-sm" onSubmit={create}>
        <label className="grid gap-1">原始音频 <input name="audio" type="file" accept=".wav" required /></label>
        <label className="grid gap-1">双语歌词 <input name="lyrics" type="file" accept=".txt" required /></label>
        <label className="grid gap-1">ASS 模板 <input name="template" type="file" accept=".ass" required onChange={(e) => {
          const input = e.currentTarget;
          const file = input.files?.[0];
          setStyles([]);
          if (file && file.size <= 2 * 1024 * 1024) void readStyleNames(file).then((names) => {
            if (input.files?.[0] === file) setStyles(names);
          }).catch(() => { if (input.files?.[0] === file) setError('无法读取 ASS 模板，请重新选择文件。'); });
        }} /></label>
        <label className="grid gap-1">歌词格式<select className={field} name="layout">
          <option value="tsv">日语 / 中文（Tab 分隔）</option><option value="ja-zh">日语行、中文行交替</option>
          <option value="zh-ja">中文行、日语行交替</option></select></label>
        <label className="grid gap-1">跳过开头非空行 <input className={`${field} w-20`} type="number" name="header_lines" min={0} max={100} defaultValue={0} required /></label>
        <details className="basis-full rounded-md border border-line px-3 py-2">
          <summary className="cursor-pointer">ASS 模板排版（默认自动识别）</summary>
          <p className="my-2 text-xs text-muted">样式决定每种语言用模板里的哪套字体、位置和边距。软件会识别模板的歌词位置标记，或使用 Original 和 Chinese 的示例字幕。其他模板可在下方选择对应样式。</p>
          <div className="flex flex-wrap gap-2">
            <label className="grid gap-1">日语用哪套样式
              <select className={field} name="ja_style"><option value="">自动识别</option>
                {styles.map((name) => <option key={name}>{name}</option>)}</select>
            </label>
            <label className="grid gap-1">中文用哪套样式
              <select className={field} name="zh_style"><option value="">自动识别</option>
                {styles.map((name) => <option key={name}>{name}</option>)}</select>
            </label>
          </div>
        </details>
        <Button type="submit" disabled={busy}>{upload === null ? '创建字幕项目' : `导入 ${Math.round(upload * 100)}%`}</Button>
      </form>
    </details>
    {error && <div role="alert"><Callout tone="danger">{error}</Callout></div>}
    {view && selected && <>
      <section className={`${panel} flex flex-wrap items-center gap-2`} aria-label="自动对齐与导出">
        <select className={field} aria-label="分离模型" value={preset} onChange={(e) => setPreset(e.target.value)}>
          <option value="melband-roformer">MelBand RoFormer</option><option value="bs-roformer">BS-RoFormer</option>
        </select>
        <Button disabled={busy} onClick={() => void act(async () => setJob(await api.post<Job>(`${base}/separate`, { preset })))}>分离人声</Button>
        <Button disabled={busy} onClick={() => void act(async () => setJob(await api.post<Job>(`${base}/align`, { audio_role: 'original', qwen })))}>原音轨对齐</Button>
        {vocals && <Button disabled={busy} onClick={() => void act(async () => setJob(await api.post<Job>(`${base}/align`, { audio_role: 'vocals', qwen })))}>人声音轨对齐</Button>}
        <label className="flex items-center gap-1.5 text-sm"><input type="checkbox" disabled={busy} checked={qwen} onChange={(e) => setQwen(e.target.checked)} />Qwen3 复核</label>
        <span className="ml-auto text-sm text-muted">待复核 {remaining} / {view.vocal.length}</span>
        {job && <div className="flex w-full items-center gap-3 text-sm" role="status">
          <progress value={job.progress} max={1} className="w-36" aria-label="处理进度" />
          <span>{job.message || ({ queued: '排队中', running: '处理中', succeeded: '已完成', failed: '失败', cancelled: '已取消' })[job.status]}</span>
          {active(job) && <Button size="sm" onClick={() => void act(async () => { await api.post(`/api/jobs/${job.id}/cancel`); })}>取消</Button>}
        </div>}
      </section>
      <section className={`${panel} flex flex-wrap items-center gap-2`} aria-label="导出字幕和时间轴">
        <Button disabled={busy || confirmed + (confirmedOnly ? 0 : suggested) === 0}
          onClick={() => void act(() => downloadFile(`${base}/export.ass${exportQuery}`, {
            filename: remaining ? 'preview.ass' : 'final.ass', chooseLocation: true,
          }))}>导出 ASS</Button>
        <label className="flex items-center gap-1 text-sm"><input type="checkbox" checked={confirmedOnly}
          onChange={(e) => setConfirmedOnly(e.target.checked)} />仅导出已确认句</label>
        <span className="text-xs text-muted">可导出 {confirmed + (confirmedOnly ? 0 : suggested)} / {view.vocal.length} 句{remaining > 0 ? ' · 当前为预览版' : ''}</span>
        <label className="ml-auto flex items-center gap-2 text-sm">JSON 内容
          <select className={field} value={jsonFile} onChange={(e) => setJsonFile(e.target.value as keyof typeof jsonFiles)}>
            {Object.entries(jsonFiles).map(([name, label]) => <option key={name} value={name}>{label}</option>)}
          </select>
        </label>
        <Button disabled={busy} onClick={() => void act(() => downloadFile(`${base}/${jsonFile}.json${exportQuery}`, {
          filename: `${jsonFile}.json`, chooseLocation: true,
        }))}>导出 JSON</Button>
      </section>
      <div className="grid items-start gap-4 lg:grid-cols-[minmax(250px,1fr)_minmax(640px,2.7fr)]">
        <nav className={`${panel} max-h-[75vh] overflow-auto`} aria-label="歌词列表">
          <h2 className="mb-2 text-sm font-semibold">歌词</h2>
          {view.vocal.map((row) => <button key={row.id} type="button" aria-current={selected.id === row.id}
            ref={(node) => { if (node) lineButtons.current.set(row.id, node); else lineButtons.current.delete(row.id); }}
            onClick={() => selectLine(row.id)} className={`block w-full rounded-md border-b border-line px-2 py-2.5 text-left text-sm ${selected.id === row.id ? 'bg-accent-soft' : 'hover:bg-surface-2'}`}>
            <span lang="ja" className="block whitespace-pre-wrap font-medium">{row.ja}</span>
            <span className="block whitespace-pre-wrap text-muted">{row.zh}</span>
            <span className={`mt-1 block font-mono text-xs ${row.status === 'review' ? 'text-warn' : 'text-ok'}`}>
              {row.status === 'review' ? '待复核' : `${format(row.start_ms)} – ${format(row.end_ms)}${row.locked ? ' · 已锁定' : ''}`}
            </span></button>)}
        </nav>
        <Editor key={selected.id} row={selected} display={savedDisplay} review={review}
          base={base} vocals={vocals} busy={busy} duration={view.view.audio.original?.duration_ms ?? 0}
          save={(track, time, locked, advance) => void act(async () => {
            const data = await api.put<StudioView>(`${base}/lines/${selected.id}`, { track, time, locked });
            setView(data);
            if (advance) {
              const index = data.vocal.findIndex((row) => row.id === selected.id);
              const next = [...data.vocal.slice(index + 1), ...data.vocal.slice(0, index)]
                .find((row) => row.status === 'review');
              if (next) selectLine(next.id);
            }
          })}
          rerun={() => void act(async () => setJob(await api.post<Job>(`${base}/align`, {
            line_id: selected.id, audio_role: vocals && player.source === 'vocals' ? 'vocals' : 'original', qwen,
          })))} onError={setError} />
      </div>
    </>}
  </main>;
}

type TimingDraft = { start_ms: number | ''; end_ms: number | ''; fade_in_ms: number | ''; fade_out_ms: number | '' };
function vocalDraft(timing: { start_ms: number | null; end_ms: number | null } | null | undefined): TimingDraft {
  return { start_ms: timing?.start_ms ?? '', end_ms: timing?.end_ms ?? '', fade_in_ms: '', fade_out_ms: '' };
}
function revealLine(wave: Waveform | null, start: number, end: number) {
  if (!wave) return;
  const windowMs = Math.max(8000, (end - start) * 2.5);
  if (wave.spanMs > windowMs) wave.zoom(windowMs / wave.spanMs, (start + end) / 2);
  wave.reveal(start, end);
}
type EditorProps = { row: Vocal; display?: Display; review?: Review; base: string; vocals: boolean; duration: number;
  busy: boolean; save: (track: Track, time: Omit<Display, 'id'> | Span | null, lock?: boolean, advance?: boolean) => void;
  rerun: () => void; onError: (message: string) => void };

function Editor({ row, display, review, base, vocals, duration, busy, save, rerun, onError }: EditorProps) {
  const playback = usePlayer();
  const position = usePlayhead();
  const [track, setTrack] = useState<Track>('vocal');
  const savedVocal = row.start_ms === null ? review?.suggested : row;
  const [vocal, setVocal] = useState(() => vocalDraft(savedVocal));
  const [screen, setScreen] = useState<TimingDraft>(display ?? { start_ms: '', end_ms: '', fade_in_ms: 0, fade_out_ms: 0 });
  const [preview, setPreview] = useState('');
  const [spectrum, setSpectrum] = useState<{ url: string; start: number; end: number; role: string } | null>(null);
  const canvas = useRef<HTMLCanvasElement>(null);
  const waveform = useRef<Waveform | null>(null);
  const positioned = useRef(false);
  const draft = track === 'vocal' ? vocal : screen;
  const setDraft = track === 'vocal' ? setVocal : setScreen;
  const locked = track === 'vocal' && row.locked;
  const role = playback.source === 'vocals' && vocals ? 'vocals' : 'original';
  const start = draft.start_ms;
  const end = draft.end_ms;
  const span = typeof start === 'number' && typeof end === 'number' && 0 <= start && start < end
    && end <= duration && Number.isInteger(start) && Number.isInteger(end) ? { start_ms: start, end_ms: end } : null;
  const overlay: OverlayUnit[] = span ? [{ id: row.id, start, end, label: track === 'vocal' ? '演唱' : '显示',
    color: track === 'vocal' ? 'manual' : 'compare', editable: !locked && !busy, locked }] as OverlayUnit[] : [];
  const current = useRef({ overlay, setDraft });
  current.current = { overlay, setDraft };

  useEffect(() => {
    if (!canvas.current) return;
    const wave = new Waveform(canvas.current, {
      onSeek: (ms) => player.seek(ms), onSelectUnit: () => {},
      onEditUnit: (_, a, b) => current.current.setDraft((old) => ({ ...old, start_ms: Math.round(a), end_ms: Math.round(b) })),
      onLoop: (a, b) => player.playRange(a, b),
      getOverlays: () => ({ units: current.current.overlay, candUnits: [], lineStarts: [], loop: player.loop,
        selectedUnitId: row.id, marks: [] }),
      getPlayhead: () => ({ ms: player.positionMs(), playing: player.playing }),
    });
    waveform.current = wave;
    wave.setDuration(duration);
    return () => { wave.dispose(); waveform.current = null; };
  }, [duration, row.id]);
  const suggestedStart = savedVocal?.start_ms ?? null;
  const suggestedEnd = savedVocal?.end_ms ?? null;
  useEffect(() => {
    setVocal(vocalDraft({ start_ms: suggestedStart, end_ms: suggestedEnd }));
    if (!positioned.current && suggestedStart !== null && suggestedEnd !== null && waveform.current) {
      positioned.current = true;
      player.seek(suggestedStart);
      revealLine(waveform.current, suggestedStart, suggestedEnd);
    }
  }, [suggestedStart, suggestedEnd]);
  const screenStart = display?.start_ms ?? '';
  const screenEnd = display?.end_ms ?? '';
  const fadeIn = display?.fade_in_ms ?? 0;
  const fadeOut = display?.fade_out_ms ?? 0;
  useEffect(() => {
    setScreen({ start_ms: screenStart, end_ms: screenEnd, fade_in_ms: fadeIn, fade_out_ms: fadeOut });
  }, [screenStart, screenEnd, fadeIn, fadeOut]);
  const aid = player.assets[role];
  const playerPid = player.pid;
  useEffect(() => {
    let alive = true;
    waveform.current?.setPeaks(null);
    if (playerPid && aid) void api.get<Peaks>(`/api/projects/${playerPid}/audio/${aid}/peaks`).then((peaks) => {
      if (alive) waveform.current?.setPeaks(peaks);
    }).catch((e: Error) => { if (alive) onError(e.message); });
    return () => { alive = false; };
  }, [aid, playerPid, onError]);
  useEffect(() => { waveform.current?.invalidate(); });

  function setTime(key: keyof TimingDraft, value: number | '') {
    setDraft((old) => ({ ...old, [key]: value }));
  }

  function saveDraft(advance = false) {
    if (!span) return;
    if (track === 'vocal') save(track, span, undefined, advance);
    else if (screen.fade_in_ms !== '' && screen.fade_out_ms !== '') {
      save(track, { ...span, fade_in_ms: screen.fade_in_ms, fade_out_ms: screen.fade_out_ms });
    }
  }

  function listen(start: number, end: number, source?: string) {
    player.pause();
    revealLine(waveform.current, start, end);
    if (source === 'vocals' && vocals) player.setSource('vocals');
    else if (source === 'original') player.setSource('original');
    player.playRange(start, end);
  }

  const looping = span && playback.playing && playback.loop.on
    && playback.loop.start === span.start_ms && playback.loop.end === span.end_ms;

  function showSpectrum() {
    const start = Math.max(0, (span?.start_ms ?? Math.round(position)) - 1500);
    const end = Math.min(duration, start + 30000, Math.max(start + 3500, (span?.end_ms ?? start) + 1500));
    if (end > start) setSpectrum({ url: `${base}/spectrum.png?role=${role}&start=${start}&end=${end}`, start, end, role });
  }

  return <section className={`${panel} space-y-4`}>
    <div className="flex flex-wrap items-center gap-2">
      <Button size="sm" onClick={() => player.toggle()}>{player.playing ? '暂停' : '播放'}</Button>
      <Button size="sm" disabled={!span} onClick={() => {
        if (looping) { player.pause(); player.setLoop(null, null); }
        else if (span) listen(span.start_ms, span.end_ms);
      }}>{looping ? '停止循环' : '循环试听'}</Button>
      <label className="flex items-center gap-1 text-sm">音轨<select className={field} value={role} onChange={(e) => player.setSource(e.target.value === 'vocals' ? 'vocals' : 'original')}>
        <option value="original">原音轨</option>{vocals && <option value="vocals">人声</option>}
      </select></label>
      <label className="flex items-center gap-1 text-sm">速度<select className={field} value={player.rate} onChange={(e) => player.setRate(Number(e.target.value))}>
        {[0.5, 0.75, 1, 1.25].map((rate) => <option key={rate} value={rate}>{rate}×</option>)}
      </select></label>
      <span className="ml-auto font-mono text-sm">{format(Math.round(position))}</span>
    </div>
    {player.error && <Callout tone="danger">{player.error}</Callout>}
    <canvas ref={canvas} className="h-36 w-full touch-none rounded-md" aria-label="音频波形，可拖动所选时间的两端" />
    <div className="flex flex-wrap gap-2">
      <Button size="sm" onClick={() => waveform.current?.zoom(0.5, span?.start_ms ?? position)}>放大</Button>
      <Button size="sm" onClick={() => waveform.current?.zoomAll()}>全曲</Button>
      <Button size="sm" onClick={showSpectrum}>查看频谱</Button>
      <Button size="sm" disabled={busy} onClick={rerun}>重跑本句</Button>
      <Button size="sm" disabled={!display && !span} onClick={() => {
        if (!display && span) {
          const ms = Math.round((span.start_ms + span.end_ms) / 2);
          setPreview(`${base}/preview.png?ms=${ms}&line_id=${row.id}&start=${span.start_ms}&end=${span.end_ms}&v=${Date.now()}`);
          return;
        }
        const ms = display && position >= display.start_ms && position < display.end_ms ? Math.round(position) :
          display ? Math.round((display.start_ms + display.end_ms) / 2) : 0;
        setPreview(`${base}/preview.png?ms=${ms}&v=${Date.now()}`);
      }}>ASS 预览</Button>
    </div>
    {spectrum?.role === role && <figure>
      <img src={spectrum.url} alt="所选音轨的频谱" className="h-[120px] w-full rounded-md" />
      <figcaption className="flex justify-between font-mono text-xs text-muted"><span>{format(spectrum.start)}</span><span>{format(spectrum.end)}</span></figcaption>
    </figure>}
    <div className="space-y-3 border-t border-line pt-4">
      <label className="flex items-center gap-2 text-sm">时间轴<select className={field} value={track} onChange={(e) => setTrack(e.target.value === 'display' ? 'display' : 'vocal')}>
        <option value="vocal">实际演唱</option><option value="display" disabled={!display}>字幕显示</option>
      </select></label>
      <div className="flex flex-wrap items-end gap-2">
        {([['start_ms', '开始'], ['end_ms', '结束'], ...(track === 'display' ? [['fade_in_ms', '淡入'], ['fade_out_ms', '淡出']] : [])] as [keyof TimingDraft, string][]).map(([key, label]) =>
          <label key={key} className="grid gap-1 text-xs">{label}（ms）<input type="number" min={0} step={1} value={draft[key]}
            disabled={locked || busy} className={`${field} w-24 font-mono`} onChange={(e) => setTime(key, e.target.value === '' ? '' : e.target.valueAsNumber)} /></label>)}
        <Button size="sm" disabled={busy || locked} onClick={() => setTime('start_ms', Math.round(position))}>设为起点</Button>
        <Button size="sm" disabled={busy || locked} onClick={() => setTime('end_ms', Math.round(position))}>设为终点</Button>
      </div>
      <div className="flex flex-wrap gap-2">
        <Button disabled={!span || busy || locked} onClick={() => saveDraft()}>{track === 'vocal' ? '确认演唱时间' : '保存显示时间'}</Button>
        {track === 'vocal' && <Button disabled={!span || busy || locked} onClick={() => saveDraft(true)}>确认并到下一待复核句</Button>}
        {track === 'vocal' && row.status === 'confirmed' && row.start_ms !== null && row.end_ms !== null &&
          <Button disabled={busy} onClick={() => save('vocal', { start_ms: row.start_ms!, end_ms: row.end_ms! }, !row.locked)}>{row.locked ? '解锁' : '锁定已确认时间'}</Button>}
        <Button disabled={busy || locked || row.status !== 'confirmed'} onClick={() => save(track, null)}>{track === 'vocal' ? '退回待复核' : '恢复自动显示时间'}</Button>
      </div>
    </div>
    {review && review.candidates.length > 0 && <div className="space-y-2 border-t border-line pt-4 text-sm">
      <h3 className="font-semibold">对齐候选 {review.onset_spread_ms !== null && <span className="ml-2 font-normal text-muted">起唱差 {review.onset_spread_ms} ms</span>}</h3>
      {review.candidates.map((c) => <div key={c.result_id} className="flex flex-wrap items-center gap-2 rounded-md bg-surface-2 p-2">
        <span title={c.model}>{c.model.split('/').at(-1)} · {c.audio_role === 'vocals' ? '人声' : '原音轨'}</span>
        <span className="font-mono text-xs">{format(c.start_ms)} – {format(c.end_ms)}</span>
        {c.issues.length > 0 && <span title={c.issues.join(', ')} className="text-xs text-warn">{c.issues.length} 项待查</span>}
        {c.crosscheck && <span className="text-xs text-ok">双模型与频谱起点一致</span>}
        {review.suggested?.result_id === c.result_id && <span className="text-xs text-muted">建议时间</span>}
        <Button size="sm" disabled={busy || c.start_ms === null || c.end_ms === null || c.start_ms >= c.end_ms}
          onClick={() => {
            if (c.start_ms === null || c.end_ms === null) return;
            setTrack('vocal');
            if (!row.locked) setVocal(vocalDraft(c));
            listen(c.start_ms, c.end_ms, c.audio_role);
          }}>{row.locked ? '试听候选' : '用此时间试听'}</Button>
      </div>)}
    </div>}
    {preview && <img src={preview} alt="libass 字幕预览" className="max-h-[420px] w-full rounded-md object-contain" onError={() => onError('字幕预览渲染失败')} />}
  </section>;
}
