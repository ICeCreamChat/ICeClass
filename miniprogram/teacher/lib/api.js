'use strict';

const edition = require('./edition');
const BASE_URL = edition.origin;
const LOGIN_PATH = '/api/auth/login';
const SESSION_PATH = '/api/session';
const STORAGE_KEY = 'iceclass.wechat.session.v1';
const AGREEMENTS_VERSION = edition.agreementsVersion;
const SESSION_COOKIE = /^iceclass_session=(?:[a-z0-9]{1,24}\.)?[A-Za-z0-9_-]+$/;
const schoolCode = user => {
  const code = user && user.school && user.school.code;
  return typeof code === 'string' && /^[a-z0-9]{1,24}$/.test(code) ? code : '';
};
const sessionChanged = () => new ApiError('账号或学校已切换，本次结果已丢弃。', 0, { code: 'session_changed' });
const schoolChanged = (message = '当前学校已切换，本次操作已停止。请刷新工作台后重新操作。') =>
  new ApiError(message, 409, { code: 'school_changed' });

class ApiError extends Error {
  constructor(message, status = 0, data = {}, ambiguous = false) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.code = data && data.code || '';
    this.data = data || {};
    this.ambiguous = ambiguous;
  }
}

function createClient(runtime, resetSchoolViews) {
  let session = null;
  let epoch = 0;
  let persistenceWarning = '';
  let schoolConflict = false;
  let refresh = null;
  const readOnly = method => ['GET', 'HEAD', 'OPTIONS'].includes(method);
  const validUser = value => value && typeof value.id === 'string' && typeof value.csrfToken === 'string' && value.csrfToken.length > 0;

  try {
    const saved = runtime && runtime.getStorageSync(STORAGE_KEY);
    if (saved && saved.agreementsVersion !== AGREEMENTS_VERSION) runtime.removeStorageSync(STORAGE_KEY);
    else if (saved && typeof saved.cookie === 'string' && SESSION_COOKIE.test(saved.cookie) &&
      validUser(saved.user) && Number.isFinite(saved.expiresAt) && saved.expiresAt > Date.now()) {
      session = { ...saved, classId: schoolCode(saved.user) ? saved.classId : '' };
    }
  } catch (_) { /* A blocked storage area does not prevent an in-memory login. */ }

  function persist() {
    if (!runtime) return;
    try {
      if (session) runtime.setStorageSync(STORAGE_KEY, session);
      else runtime.removeStorageSync(STORAGE_KEY);
      persistenceWarning = '';
    } catch (_) {
      persistenceWarning = '本机未能保存登录状态，关闭小程序后可能需要重新登录。';
    }
  }

  function clearSession() {
    epoch += 1;
    session = null;
    refresh = null;
    schoolConflict = false;
    persist();
  }

  function getUser() {
    if (session && session.expiresAt <= Date.now()) clearSession();
    return session ? session.user : null;
  }

  function validatePath(path) {
    if (typeof path !== 'string' || !/^\/api\/[A-Za-z0-9_/?=&%.+,:@-]+$/.test(path) || path.split('?')[0].split('/').some(part => part === '..' || /%2e|%2f|%5c/i.test(part))) {
      throw new ApiError('接口地址无效。');
    }
  }

  function headers(auth, method, sessionRead = false) {
    const result = { 'Content-Type': 'application/json' };
    if (auth) {
      const user = getUser();
      if (!user) throw new ApiError('登录已过期，请重新登录；当前页面内容会保留。', 401);
      result.Cookie = session.cookie;
      if (!sessionRead) {
        const code = schoolCode(user);
        if (schoolConflict || !code || (refresh && refresh.verifySchool)) {
          restoreSession().catch(() => {});
          throw schoolConflict ? schoolChanged() : schoolChanged('正在确认当前学校，请刷新工作台后重新操作。');
        }
        result['X-ICeClass-School'] = code;
      }
      if (!readOnly(method)) result['X-CSRF-Token'] = user.csrfToken;
    }
    return result;
  }

  function responseData(response) {
    let data = response.data;
    if (typeof data === 'string') {
      if (!data && response.statusCode === 204) return {};
      try { data = JSON.parse(data); } catch (_) { throw new ApiError('服务器返回了无法读取的内容，请稍后重试。', response.statusCode); }
    }
    if (data === undefined && response.statusCode === 204) return {};
    if (!data || typeof data !== 'object' || Array.isArray(data)) throw new ApiError('服务器返回了无法读取的内容，请稍后重试。', response.statusCode);
    return data;
  }

  function invalidateSchool() {
    epoch += 1;
    refresh = null;
    session.classId = '';
    schoolConflict = true;
    persist();
  }

  function checked(response, auth, requestEpoch, method = 'GET', sessionRead = false) {
    if (requestEpoch !== epoch) throw sessionChanged();
    const succeeded = response.statusCode >= 200 && response.statusCode < 300;
    const uncertainFailure = !readOnly(method) && (response.statusCode === 408 || response.statusCode >= 500);
    const uncertainMessage = '未能确认操作结果。请先刷新记录核对，避免重复提交。';
    let data;
    try { data = responseData(response); }
    catch (error) {
      if ((!readOnly(method) && succeeded) || uncertainFailure) throw new ApiError(uncertainMessage, response.statusCode, {}, true);
      if (response.statusCode !== 401 && response.statusCode !== 403) throw error;
      data = {};
    }
    if (!succeeded) {
      if (auth && !sessionRead && response.statusCode === 409 && data.code === 'school_changed') {
        invalidateSchool();
        restoreSession().catch(() => {});
        throw schoolChanged();
      }
      if (auth && !sessionRead && response.statusCode === 401) clearSession();
      const fallback = response.statusCode === 401 ? '登录已过期，请重新登录；当前页面内容会保留。'
        : response.statusCode === 403 ? '当前账号没有执行此操作的权限。'
          : `请求失败（${response.statusCode || '未知状态'}），请稍后重试。`;
      throw new ApiError(uncertainFailure ? uncertainMessage : typeof data.error === 'string' ? data.error : fallback, response.statusCode, data, uncertainFailure);
    }
    return data;
  }

  function networkError(method, path, failure) {
    if (path === LOGIN_PATH) {
      const blockedDomain = /url not in domain list/i.test(failure && failure.errMsg || '');
      return new ApiError(blockedDomain
        ? '微信未允许连接学校服务器。请联系管理员配置小程序服务器域名。'
        : '未能连接学校服务器。请检查网络后重试。', 0, {}, !blockedDomain);
    }
    return new ApiError(readOnly(method)
      ? '网络连接失败。请检查网络，或联系管理员核对小程序服务器域名。'
      : '未能确认操作结果。请先刷新记录核对，避免重复提交。', 0, {}, !readOnly(method));
  }

  function settle(resolve, reject, requestEpoch, value) {
    // A conflict can arrive after another callback has supplied a result in the same turn.
    Promise.resolve().then(() => {
      if (requestEpoch !== epoch) reject(sessionChanged());
      else resolve(value);
    });
  }

  function sendRequest(path, options, sessionRead = false) {
    return new Promise((resolve, reject) => {
      let header;
      const method = (options.method || 'GET').toUpperCase();
      const auth = options.auth !== false;
      try { validatePath(path); header = headers(auth, method, sessionRead); } catch (error) { reject(error); return; }
      if (!runtime || typeof runtime.request !== 'function') { reject(new ApiError('微信网络功能暂不可用。')); return; }
      const requestEpoch = epoch;
      const stream = typeof options.onEvent === 'function' && typeof edition.stream === 'function'
        ? edition.stream(options.onEvent)
        : null;
      if (stream) header.Accept = 'application/x-ndjson';
      if (options.contentType) header['Content-Type'] = options.contentType;
      const requestTask = runtime.request({
        url: BASE_URL + path, method, data: options.data, header, timeout: options.timeout || 15000,
        ...(stream && stream.options),
        success(response) {
          try {
            if (stream && response.statusCode >= 200 && response.statusCode < 300) {
              if (requestEpoch !== epoch) throw sessionChanged();
              try { stream.finish(response.data); } catch (_) {
                throw new ApiError('回复未完整收到。请先核对历史对话和操作结果。', 0, {}, true);
              }
              settle(resolve, reject, requestEpoch);
              return;
            }
            const data = checked(response, auth, requestEpoch, method, sessionRead);
            settle(resolve, reject, requestEpoch, options.response ? { data, response } : data);
          } catch (error) { reject(error); }
        },
        fail(failure) { reject(requestEpoch !== epoch ? sessionChanged() : networkError(method, path, failure)); }
      });
      if (stream && requestTask && typeof requestTask.onChunkReceived === 'function') {
        requestTask.onChunkReceived(({ data }) => { if (requestEpoch === epoch) stream.chunk(data); });
      }
    });
  }

  function request(path, options = {}) {
    return sendRequest(path, options);
  }

  function extractCookie(response) {
    const lines = Array.isArray(response.cookies) ? response.cookies.slice() : [];
    Object.keys(response.header || {}).forEach(key => {
      if (key.toLowerCase() === 'set-cookie') {
        const value = response.header[key];
        lines.push(...(Array.isArray(value) ? value : [String(value)]));
      }
    });
    for (const line of lines) {
      if (typeof line !== 'string' || /[\r\n\x00]/.test(line)) continue;
      const match = /(?:^|, *)(iceclass_session=[^;]*)(?:;|$)/.exec(line);
      if (match && SESSION_COOKIE.test(match[1])) {
        const maxAge = /;\s*max-age=(-?\d+)/i.exec(line);
        const expires = /;\s*expires=([^;]+)/i.exec(line);
        const expiresAt = maxAge ? Date.now() + Number(maxAge[1]) * 1000 : expires ? Date.parse(expires[1]) : Date.now() + 86400000;
        if (!Number.isFinite(expiresAt) || expiresAt <= Date.now()) return null;
        return { cookie: match[1], expiresAt };
      }
    }
    return null;
  }

  async function login(username, password, isCurrent = () => true, selectedSchool) {
    clearSession();
    const loginEpoch = epoch;
    const data = { username: String(username).trim(), password, ...(selectedSchool ? { schoolCode: selectedSchool } : {}) };
    const result = await request(LOGIN_PATH, { method: 'POST', data, auth: false, response: true });
    if (loginEpoch !== epoch) throw sessionChanged();
    if (!isCurrent()) return null;
    const cookie = extractCookie(result.response);
    if (!cookie || !validUser(result.data.user) || !schoolCode(result.data.user)) {
      throw new ApiError('未能建立有效登录会话，请重试或联系学校管理员。');
    }
    session = { ...cookie, user: result.data.user, classId: '', agreementsVersion: AGREEMENTS_VERSION };
    persist();
    return session.user;
  }

  function refreshSession(verifySchool = false) {
    const user = getUser();
    if (!user) return Promise.resolve(null);
    if (refresh) {
      if (verifySchool) refresh.verifySchool = true;
      return refresh.promise;
    }
    const current = refresh = { verifySchool };
    const source = session;
    let restoreEpoch = epoch;
    current.promise = sendRequest(SESSION_PATH, {}, true).catch(error => {
      if (error.status === 401) return { authenticated: false };
      throw error;
    }).then(async data => {
      if (restoreEpoch !== epoch) throw sessionChanged();
      const restored = data.authenticated && validUser(data.user) && data.user.id === user.id && schoolCode(data.user)
        ? data.user : null;
      const scopeChanged = restored && (restored.csrfToken !== user.csrfToken || schoolCode(restored) !== schoolCode(user));
      if (scopeChanged && !schoolConflict) {
        epoch += 1;
        restoreEpoch = epoch;
        source.classId = '';
        // The candidate handles an intentional school switch in its own page.
        if (current.verifySchool) {
          schoolConflict = true;
          persist();
        }
      }
      if (schoolConflict && resetSchoolViews) await resetSchoolViews(restored, () => restoreEpoch === epoch);
      if (restoreEpoch !== epoch) throw sessionChanged();
      if (!restored) { clearSession(); return null; }
      source.user = restored;
      schoolConflict = false;
      persist();
      return restored;
    }).finally(() => { if (refresh === current) refresh = null; });
    return current.promise;
  }

  function restoreSession() { return refreshSession(); }

  async function logout() {
    if (!getUser()) { clearSession(); return; }
    const source = session;
    if (refresh || schoolConflict || !schoolCode(source.user)) await restoreSession();
    if (session !== source) {
      if (session) throw sessionChanged();
      return;
    }
    const logoutEpoch = epoch;
    try { await request('/api/auth/logout', { method: 'POST' }); }
    catch (error) {
      if (error.status === 403 && logoutEpoch === epoch) {
        await refreshSession(true);
        if (logoutEpoch !== epoch) throw schoolChanged();
      }
      throw error;
    }
    if (logoutEpoch !== epoch) throw sessionChanged();
    clearSession();
  }

  function upload(path, filePath, formData) {
    return new Promise((resolve, reject) => {
      let header;
      try { validatePath(path); header = headers(true, 'POST'); delete header['Content-Type']; } catch (error) { reject(error); return; }
      if (!runtime || typeof runtime.uploadFile !== 'function') { reject(new ApiError('微信文件上传功能暂不可用。')); return; }
      const requestEpoch = epoch;
      runtime.uploadFile({
        url: BASE_URL + path, filePath, name: 'audio', formData, header, timeout: 30000,
        success(response) {
          try { settle(resolve, reject, requestEpoch, checked(response, true, requestEpoch, 'POST')); }
          catch (error) { reject(error); }
        },
        fail() { reject(requestEpoch !== epoch ? sessionChanged() : networkError('POST')); }
      });
    });
  }

  function download(path) {
    return new Promise((resolve, reject) => {
      let header;
      try { validatePath(path); header = headers(true, 'GET'); } catch (error) { reject(error); return; }
      if (!runtime || typeof runtime.downloadFile !== 'function') { reject(new ApiError('微信文件下载功能暂不可用。')); return; }
      const requestEpoch = epoch;
      runtime.downloadFile({
        url: BASE_URL + path, header, timeout: 30000,
        async success(response) {
          try {
            if (requestEpoch !== epoch) throw sessionChanged();
            // wx.downloadFile reports the HTTP status and a path, without a JSON response body.
            if (response.statusCode === 409) {
              const previous = session.user;
              const current = await refreshSession(true);
              if (!current) throw new ApiError('登录已过期，请重新登录后再下载。', 401);
              if (schoolCode(current) !== schoolCode(previous) || current.csrfToken !== previous.csrfToken) throw schoolChanged();
            }
            checked({ ...response, data: {} }, true, requestEpoch);
            if (!response.tempFilePath) throw new ApiError('没有收到文件，请重新下载。');
            settle(resolve, reject, requestEpoch, response.tempFilePath);
          } catch (error) { reject(error); }
        },
        fail() { reject(requestEpoch !== epoch ? sessionChanged() : networkError('GET')); }
      });
    });
  }

  return {
    request, login, logout, restoreSession, getUser, clearSession, upload, download,
    getClassId() { return schoolCode(getUser()) && !schoolConflict ? session.classId || '' : ''; },
    selectClass(classId) {
      if (schoolCode(getUser()) && !schoolConflict) { session.classId = String(classId || ''); persist(); }
    },
    getPersistenceWarning() { return persistenceWarning; }
  };
}

function resetSchoolViews(user, isCurrent) {
  return new Promise((resolve, reject) => {
    if (typeof wx.disableAlertBeforeUnload === 'function') wx.disableAlertBeforeUnload();
    wx.reLaunch({
      url: '/pages/workbench/index',
      success() {
        resolve();
        if (!isCurrent()) return;
        const school = user && (user.school.name || schoolCode(user));
        wx.showModal({
          title: '当前学校已切换',
          content: '原学校页面和未保存的草稿已清除。' + (school ? `当前学校为${school}。请在原学校核对已发送的操作。` : '请重新登录。'),
          showCancel: false
        });
      },
      fail() { reject(new ApiError('当前学校已切换，请重新打开小程序。', 409, { code: 'school_changed' })); }
    });
  });
}

module.exports = Object.assign(createClient(typeof wx === 'undefined' ? null : wx, resetSchoolViews), { createClient, ApiError, BASE_URL });
