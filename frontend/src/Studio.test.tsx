import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { expect, test, vi } from 'vitest';
import Studio from './Studio';
import { player } from '@/audio/player';
import { downloadFile } from '@/lib/api';
import { fixturePV, mockApi, renderUI } from '@/test/helpers';

test('auditions a chosen interval and advances only after saving it', async () => {
  vi.spyOn(player, 'syncAssets').mockResolvedValue(undefined);
  const listen = vi.spyOn(player, 'playRange').mockImplementation(() => {});
  const first = { id: 'first', ja: '青い空', zh: '蓝天', start_ms: null, end_ms: null, status: 'review', locked: false };
  const second = { ...first, id: 'second', ja: '朝の光', zh: '晨光' };
  const candidate = { result_id: 'mms', model: 'MMS', audio_role: 'original', start_ms: 860, end_ms: 1500, status: 'ok', issues: [] };
  const alternative = { ...candidate, result_id: 'other', start_ms: 920 };
  const data = {
    ...fixturePV(), vocal: [first, second], display: [], review: [
      { id: 'first', suggested: candidate, candidates: [candidate, alternative], onset_spread_ms: 60 },
      { id: 'second', suggested: null, candidates: [], onset_spread_ms: null },
    ],
  };
  const id = data.project.id;
  const api = mockApi({
    'GET /api/projects/': () => [],
    [`GET /api/studio/${id}`]: () => data,
    'GET /api/studio': () => [{ id, name: '现场项目' }],
    [`PUT /api/studio/${id}/lines/first`]: (call) => ({
      ...data, vocal: [{ ...first, ...call.body.time, status: 'confirmed' }, second],
    }),
  });
  renderUI(<Studio />);
  const choices = await screen.findAllByRole('button', { name: '用此时间试听' });
  expect(screen.getByRole('button', { name: '导出 ASS' })).toBeEnabled();
  await userEvent.click(choices[1]);
  expect(listen).toHaveBeenCalledWith(920, 1500);
  expect(screen.getByLabelText('开始（ms）')).toHaveValue(920);
  expect(api.find('PUT', '/lines/')).toHaveLength(0);
  await userEvent.click(screen.getByRole('button', { name: '确认并到下一待复核句' }));
  await waitFor(() => expect(screen.getByRole('button', { name: /朝の光/ })).toHaveAttribute('aria-current', 'true'));
  expect(api.find('PUT', '/lines/')[0].body).toEqual({ track: 'vocal', time: { start_ms: 920, end_ms: 1500 } });
});

test('deletes a project only after confirming and clears its editor', async () => {
  vi.spyOn(player, 'syncAssets').mockResolvedValue(undefined);
  const data = { ...fixturePV(), vocal: [], display: [], review: [] };
  const id = data.project.id;
  let projects = [{ id, name: '旧项目' }];
  const api = mockApi({
    'GET /api/projects/': () => [],
    [`GET /api/studio/${id}`]: () => data,
    'GET /api/studio': () => projects,
    [`DELETE /api/projects/${id}`]: () => { projects = []; return { ok: true }; },
  });
  renderUI(<Studio />);
  const remove = await screen.findByRole('button', { name: '删除项目' });
  await waitFor(() => expect(remove).toBeEnabled());
  await userEvent.click(remove);
  expect(api.find('DELETE', '/api/projects/')).toHaveLength(0);
  await userEvent.click(within(screen.getByRole('group', { name: '确认' })).getByRole('button', { name: '删除' }));
  await waitFor(() => expect(screen.queryByRole('button', { name: '删除项目' })).not.toBeInTheDocument());
  expect(api.find('DELETE', '/api/projects/')).toHaveLength(1);
});

test('writes the requested export to the selected file', async () => {
  const write = vi.fn().mockResolvedValue(undefined);
  const close = vi.fn().mockResolvedValue(undefined);
  const pick = vi.fn().mockResolvedValue({ createWritable: async () => ({ write, close }) });
  Object.defineProperty(window, 'showSaveFilePicker', { value: pick, configurable: true });
  try {
    mockApi({ 'GET /preview.ass': () => new Response('[Script Info]') });
    await downloadFile('/preview.ass', { filename: 'preview.ass', chooseLocation: true });
    expect(pick).toHaveBeenCalledWith({ suggestedName: 'preview.ass' });
    expect(await write.mock.calls[0][0].text()).toBe('[Script Info]');
    expect(close).toHaveBeenCalledOnce();
  } finally {
    Reflect.deleteProperty(window, 'showSaveFilePicker');
  }
});
