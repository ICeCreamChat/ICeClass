'use strict';
const api = require('../../lib/api');
const ui = require('../../lib/ui');
const edition = require('../../lib/edition');

// The PNG uses the same six aligned frames and pose order as the web login.
const MASCOT_FRAMES = { open: 0, cover: 3, peek: 4 };
const MASCOT_SEQUENCES = {
  open: [[], [0], [1, 0], [2, 1, 0], [5, 0], [0]],
  cover: [[1, 2, 3], [2, 3], [3], [], [3], [1, 2, 3]],
  peek: [[1, 2, 3, 4], [2, 3, 4], [3, 4], [4], [], [1, 2, 3, 4]],
};

Page({
  data: {
    username: '', password: '', passwordHidden: true, passwordFocus: false,
    selectSchool: Boolean(edition.selectSchool), schoolCode: 'mas22',
    accepted: false, busy: false, error: '', mascotPose: 'open', mascotFrame: 0,
  },
  onShow() { ui.applyAppearance(this); },
  onHide() {
    if (this._attempt) {
      this._attempt = null;
      this.setData({ busy: false, password: '', passwordHidden: true, passwordFocus: false });
    }
    this.updateMascot(true);
  },
  onUnload() {
    this._attempt = null;
    clearTimeout(this._mascotTimer);
  },
  input(event) { const key = event.currentTarget.dataset.field; if (['username', 'password', 'schoolCode'].includes(key)) this.setData({ [key]: event.detail.value }); },
  focusPassword() {
    if (this.data.busy || this.data.passwordFocus) return;
    this.setData({ passwordFocus: true });
    this.updateMascot();
  },
  blurPassword() {
    if (!this.data.passwordFocus) return;
    this.setData({ passwordFocus: false });
    this.updateMascot();
  },
  togglePassword() {
    this.setData({ passwordHidden: !this.data.passwordHidden });
    this.updateMascot();
  },
  updateMascot(settle = false) {
    const { passwordHidden, passwordFocus, mascotFrame, mascotPose } = this.data;
    // The visibility button can take focus away from the native password field.
    const pose = !passwordHidden ? 'peek' : passwordFocus ? 'cover' : 'open';
    if (!settle && pose === mascotPose) return;
    clearTimeout(this._mascotTimer);
    this._mascotTimer = null;
    if (settle) {
      this.setData({ mascotPose: pose, mascotFrame: MASCOT_FRAMES[pose] });
      return;
    }
    this.setData({ mascotPose: pose });
    const frames = MASCOT_SEQUENCES[pose][mascotFrame];
    if (!frames.length) return;
    const spacing = pose === 'open' ? 110 : 145;
    let next = 0;
    const step = () => {
      this.setData({ mascotFrame: frames[next++] });
      this._mascotTimer = next < frames.length ? setTimeout(step, spacing) : null;
    };
    this._mascotTimer = setTimeout(step, 70);
  },
  changeConsent(event) {
    if (this.data.busy || this._leaving) return;
    this.setData({ accepted: event.detail.value.includes('agree'), error: '' });
  },
  async submit() {
    if (this.data.busy || this._leaving) return;
    if (!this.data.accepted) { this.setData({ error: '请先阅读协议并勾选同意。不同意可取消登录。' }); return; }
    if (!this.data.username.trim() || !this.data.password) { this.setData({ error: '请输入学校账号和密码。' }); return; }
    const schoolCode = this.data.selectSchool ? this.data.schoolCode.trim().toLowerCase() : undefined;
    if (this.data.selectSchool && !/^[a-z0-9]{1,24}$/.test(schoolCode)) { this.setData({ error: '请输入有效的学校编码。' }); return; }
    const attempt = this._attempt = {};
    const isCurrent = () => this._attempt === attempt;
    this.setData({ busy: true, error: '' });
    try {
      await api.login(this.data.username, this.data.password, isCurrent, schoolCode);
      if (!isCurrent()) return;
      const warning = api.getPersistenceWarning();
      this.leave();
      if (warning) ui.toast(warning);
    } catch (error) {
      if (!isCurrent()) return;
      this._attempt = null;
      this.setData({ busy: false, error: error.message });
    }
  },
  leave() {
    if (this._leaving) return;
    this._leaving = true;
    this._attempt = null;
    this.setData({ username: '', password: '', passwordHidden: true, passwordFocus: false, accepted: false, busy: false, error: '' });
    this.updateMascot(true);
    const home = () => wx.reLaunch({
      url: '/pages/workbench/index',
      fail: () => { this._leaving = false; this.setData({ error: '未能返回首页，请重试。' }); }
    });
    if (getCurrentPages().length > 1) wx.navigateBack({ fail: home });
    else home();
  },
  openAgreement: ui.openAgreement
});
