const params = new URLSearchParams(location.search);
const android = document.getElementById('androidSteps');
const apple = document.getElementById('appleSteps');
const androidTab = document.getElementById('androidTab');
const appleTab = document.getElementById('appleTab');
function tab(isApple) {
  android.hidden = isApple; apple.hidden = !isApple;
  androidTab.setAttribute('aria-pressed', String(!isApple));
  appleTab.setAttribute('aria-pressed', String(isApple));
}
androidTab.onclick = () => tab(false);
appleTab.onclick = () => tab(true);
tab(/iPhone|iPad|iPod/.test(navigator.userAgent));
fetch('api/setup?' + params.toString(), { cache: 'no-store', signal: AbortSignal.timeout(5000) }).then(async response => {
  if (!response.ok) throw new Error('二维码已失效，请重新扫描电脑程序中的二维码。');
  return response.json();
}).then(async info => {
  const button = document.getElementById('openPhone');
  button.href = info.phoneUrl; button.setAttribute('aria-disabled', 'false');
  document.getElementById('setupStatus').textContent = '正在连接摄像头…';
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 3000);
  try {
    const response = await fetch(new URL('/api/browser-ready', info.phoneUrl), { signal: controller.signal });
    if (response.ok && (await response.json()).ready) { location.replace(info.phoneUrl); return; }
  } catch (_) { /* Untrusted HTTPS stays on the one-time setup instructions. */ }
  finally { clearTimeout(timeout); }
  document.getElementById('certificateSetup').hidden = false;
  document.getElementById('setupConnection').textContent = '待设置';
  document.getElementById('setupConnection').dataset.state = 'waiting';
  document.getElementById('setupHeading').textContent = '首次连接证书';
  document.getElementById('setupCertificate').textContent = '证书 · ' + info.certificateName;
  document.getElementById('setupStatus').textContent = '';
}).catch(error => {
  document.getElementById('setupHeading').textContent = '暂时无法连接';
  document.getElementById('setupConnection').textContent = '连接异常';
  document.getElementById('setupConnection').dataset.state = 'error';
  document.getElementById('setupStatus').textContent = error.message;
});
