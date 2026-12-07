const hostName = "cn.transnow.ember";
const indicatorTitle = "用雪烬小卡记录当前网页";
let current = null;
let port = null;
let closeTimer = null;

function indicator(tabId, badge, title) {
  chrome.action.setBadgeText({ tabId, text: badge }).catch(() => {});
  chrome.action.setTitle({ tabId, title }).catch(() => {});
}

function stop() {
  const last = current;
  current = null;
  if (!last) return;
  chrome.tabs.sendMessage(last.tabId, { stop: last.token }, { frameId: 0 }).catch(() => {});
  indicator(last.tabId, "", indicatorTitle);
  if (last.page && port) {
    try { port.postMessage({ ...last.page, type: "clear" }); } catch { /* Already closed. */ }
  }
  clearTimeout(closeTimer);
  closeTimer = setTimeout(() => {
    if (!current && port) { const connection = port; port = null; connection.disconnect(); }
  }, 1500);
}

function connection() {
  clearTimeout(closeTimer);
  if (port) return port;
  const opened = chrome.runtime.connectNative(hostName);
  port = opened;
  opened.onDisconnect.addListener(() => {
    const error = chrome.runtime.lastError?.message;
    if (opened !== port) return;
    port = null;
    const tabId = current?.tabId;
    stop();
    if (tabId != null) {
      indicator(tabId, "!", "未连接雪烬，请检查 Windows 软件和本机连接注册。");
      if (error) console.warn("雪烬连接已关闭", error);
    }
  });
  return opened;
}

// Runs in the isolated world of the one document on which the action was invoked.
function observePage(token) {
  if (!["http:", "https:"].includes(location.protocol)) return null;
  globalThis.__emberStop?.();
  const url = location.href;
  const clean = (value, limit) => (value || "").trim().replace(/\s+/g, " ").slice(0, limit);
  const title = clean(document.title || location.hostname, 280);
  const description = document.querySelector('meta[name="description" i]')?.content
    || document.querySelector('meta[property="og:description" i]')?.content;
  const summary = clean(description || document.querySelector("article p, main p")?.textContent, 180);
  function percent() {
    const doc = document.scrollingElement || document.documentElement;
    const max = doc.scrollHeight - doc.clientHeight;
    return max <= 1 ? 100 : Math.max(0, Math.min(100, Math.round(doc.scrollTop * 100 / max)));
  }

  const controller = new AbortController();
  const options = { passive: true, signal: controller.signal };
  let timer = null;
  let last = percent();
  function shutdown() {
    controller.abort();
    clearTimeout(timer);
    chrome.runtime.onMessage.removeListener(stopListener);
    if (globalThis.__emberStop === shutdown) delete globalThis.__emberStop;
  }
  function report(value) { chrome.runtime.sendMessage({ token, ...value }).catch(shutdown); }
  function clear() { shutdown(); report({ type: "clear" }); }
  function stopListener(message) { if (message?.stop === token) shutdown(); }
  function checkLocation() { if (location.href !== url) clear(); }
  function tick() {
    if (location.href !== url || document.hidden) { clear(); return; }
    const progress = percent();
    if (progress !== last) { last = progress; report({ type: "progress", progress }); }
  }
  function enqueue() {
    if (timer != null) return;
    timer = setTimeout(() => { timer = null; tick(); }, 180);
  }
  chrome.runtime.onMessage.addListener(stopListener);
  globalThis.__emberStop = shutdown;
  window.addEventListener("scroll", enqueue, options);
  window.addEventListener("resize", enqueue, options);
  window.addEventListener("pagehide", clear, options);
  window.addEventListener("hashchange", checkLocation, options);
  window.addEventListener("popstate", checkLocation, options);
  window.navigation?.addEventListener("currententrychange", checkLocation, options);
  document.addEventListener("visibilitychange", () => { if (document.hidden) clear(); }, options);
  return { url, title, summary, progress: last };
}

chrome.action.onClicked.addListener(async tab => {
  stop();
  if (tab.id == null || !tab.active) return;
  const request = { tabId: tab.id, windowId: tab.windowId, token: crypto.randomUUID(), page: null };
  current = request;
  try {
    const [frame] = await chrome.scripting.executeScript({
      target: { tabId: tab.id }, func: observePage, args: [request.token]
    });
    if (current !== request) return;
    if (!frame?.result) throw new Error("unsupported page");
    request.documentId = frame.documentId;
    request.page = frame.result;
    connection().postMessage({ ...request.page, type: "open" });
    indicator(tab.id, "", "雪烬 · 已发送到收录小卡");
  } catch {
    if (current === request) {
      stop();
      indicator(tab.id, "!", "未能打开小卡，请在普通网页重试并检查本机连接。");
    }
  }
});

chrome.runtime.onMessage.addListener((msg, sender) => {
  const active = current;
  if (!active || sender.tab?.id !== active.tabId || sender.frameId !== 0 || msg?.token !== active.token) return;
  if (msg.type === "clear") { stop(); return; }
  if (!active.page || sender.documentId !== active.documentId || msg.type !== "progress" || !Number.isFinite(msg.progress)) return;
  active.page.progress = Math.max(0, Math.min(100, Math.round(msg.progress)));
  try { port?.postMessage({ ...active.page, type: "progress" }); }
  catch { stop(); }
});
chrome.tabs.onActivated.addListener(info => { if (current && info.tabId !== current.tabId) stop(); });
chrome.tabs.onRemoved.addListener(id => { if (id === current?.tabId) stop(); });
chrome.tabs.onUpdated.addListener((id, change) => {
  if (id !== current?.tabId) return;
  if (change.status === "loading" || (current.page && change.url && change.url !== current.page.url)) stop();
});
chrome.windows.onFocusChanged.addListener(id => {
  if (current && id !== chrome.windows.WINDOW_ID_NONE && id !== current.windowId) stop();
});
