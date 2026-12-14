'use strict';
const api = require('../../lib/api');
const ui = require('../../lib/ui');
Page({
  data: { classes: [], classNames: [], classIndex: 0, classId: '', messages: [], loading: false, busy: false, playingId: '', error: '', sessionExpired: false },
  onShow() { this.load(); },
  stopPlayback() {
    this._playGeneration = (this._playGeneration || 0) + 1;
    if (this._audio) { this._audio.stop(); this._audio.destroy(); this._audio = null; }
    this.setData({ playingId: '', busy: Boolean(this._deleting) });
  },
  onHide() {
    this._generation = (this._generation || 0) + 1;
    this.stopPlayback();
    this.setData({ loading: false });
  },
  onUnload() { this.onHide(); },
  onPullDownRefresh() { this.load(); },
  async load() {
    this.stopPlayback();
    const generation = this._generation = (this._generation || 0) + 1;
    const owner = api.getUser();
    this.setData({ messages: [], classes: [], classNames: [], classIndex: 0, classId: '', loading: false });
    if (!ui.requireLogin() || !owner) { wx.stopPullDownRefresh(); return; }
    const current = () => {
      const user = api.getUser();
      return generation === this._generation && user && user.id === owner.id && user.school?.code === owner.school?.code;
    };
    this.setData({ loading: true, error: '', sessionExpired: false });
    try {
      if (!(api.getUser().permissions || {}).receiveClassroomVoice) throw new Error('教室来音仅供本班班主任和上级管理人员接收。');
      await ui.loadClasses(this, current);
      if (!current()) return;
      const classes = this.data.classes.filter(item => item.canReceiveVoice);
      const classIndex = Math.max(0, classes.findIndex(item => item.id === this.data.classId));
      const classId = classes[classIndex] ? classes[classIndex].id : '';
      if (!current()) return;
      this.setData({ classes, classNames: classes.map(item => item.name), classIndex, classId });
      if (!classId) { this.setData({ messages: [] }); return; }
      const data = await api.request('/api/classroom-voice?' + ui.query({ classId }));
      if (current() && this.data.classId === classId) this.setData({ messages: data.messages.map(item => ({ ...item, time: ui.formatTime(item.created_at), duration: Math.round(item.audio_duration_ms / 1000) })) });
    } catch (error) { if (generation === this._generation) ui.fail(this, error); }
    finally { if (generation === this._generation) this.setData({ loading: false }); wx.stopPullDownRefresh(); }
  },
  changeClass(event) { if (this.data.busy) return; ui.chooseClass(this, event.detail.value); this.load(); },
  async play(event) {
    if (this.data.busy || this.data.loading || !ui.requireLogin()) return;
    const item = this.data.messages.find(row => row.id === event.currentTarget.dataset.id); if (!item) return;
    if (this.data.playingId === item.id) { this.stopPlayback(); return; }
    if (this._audio) { this._audio.stop(); this._audio.destroy(); }
    const generation = this._playGeneration = (this._playGeneration || 0) + 1;
    this.setData({ busy: true, error: '', playingId: '' });
    try {
      const path = await api.download(item.audio_url);
      if (generation !== this._playGeneration || !ui.requireLogin()) return;
      const audio = this._audio = wx.createInnerAudioContext();
      audio.onPlay(async () => {
        if (generation !== this._playGeneration || !ui.requireLogin()) return;
        this.setData({ playingId: item.id });
        if (item.played_by_me) return;
        try {
          await api.request('/api/classroom-voice/' + encodeURIComponent(item.id) + '/played', { method: 'POST' });
          if (generation === this._playGeneration) this.setData({ messages: this.data.messages.map(row => row.id === item.id ? { ...row, played_by_me: true } : row) });
        } catch (error) {
          if (generation === this._playGeneration) ui.fail(this, error);
        }
      });
      audio.onEnded(() => { if (generation === this._playGeneration) this.setData({ playingId: '' }); });
      audio.onError(() => { if (generation === this._playGeneration) this.setData({ error: '录音播放失败，请重新尝试。', playingId: '' }); });
      audio.src = path; audio.play();
    } catch (error) { if (generation === this._playGeneration) ui.fail(this, error); }
    finally { if (generation === this._playGeneration) this.setData({ busy: false }); }
  },
  async remove(event) {
    if (this.data.busy || this._deleting || !ui.requireLogin()) return;
    const item = this.data.messages.find(row => row.id === event.currentTarget.dataset.id); if (!item) return;
    const generation = this._generation;
    this._deleting = true;
    this.setData({ busy: true, error: '' });
    try {
      if (!await ui.confirm('删除来音', '删除' + item.class_name + '在' + item.time + '发送的来音和原始音频？', '删除来音')) return;
      if (generation !== this._generation) return;
      await api.request('/api/classroom-voice/' + encodeURIComponent(item.id), { method: 'DELETE' });
      if (this.data.playingId === item.id && this._audio) this._audio.stop();
      if (generation === this._generation) await this.load();
    } catch (error) { if (generation === this._generation) ui.fail(this, error); } finally { this._deleting = false; this.setData({ busy: false }); }
  },
  relogin: ui.relogin
});
