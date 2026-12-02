/**
 * Google Apps Script вебхук для приёма обезличенных Camera2 / CamX / CHI-дампов H3H Cam
 * и сохранения их в папку Google Drive `H3H-Cam-Diagnostics`.
 *
 * Как развернуть за 2 минуты:
 * 1. Откройте https://script.google.com/ → Новый проект → вставьте этот файл целиком.
 * 2. Выберите функцию `setupFolder` сверху и нажмите «Выполнить» (подтвердите доступ к своему Drive).
 *    Скрипт создаст (или найдёт) папку `H3H-Cam-Diagnostics` и сохранит её ID в Script Properties.
 * 3. Нажмите «Начать развёртывание» (Deploy) → «Новое развёртывание» → тип «Веб-приложение»:
 *    - Запуск от имени: «От моего имени (Me)»
 *    - У кого есть доступ: «Все (Anyone)»
 * 4. Скопируйте выданный URL вида `https://script.google.com/macros/s/.../exec` и вставьте его в
 *    `DiagnosticUploader.DefaultWebhookUrl` (Windows) и `DiagnosticUploader.DEFAULT_WEBHOOK_URL` (Android).
 */

const FOLDER_NAME = 'H3H-Cam-Diagnostics';
const MAX_PAYLOAD_BYTES = 1024 * 1024;
const MAX_UPLOADS_PER_HOUR = 60;

function setupFolder() {
  const props = PropertiesService.getScriptProperties();
  let folderId = props.getProperty('FOLDER_ID');
  let folder = null;

  if (folderId) {
    try { folder = DriveApp.getFolderById(folderId); } catch (_) { folder = null; }
  }
  if (!folder) {
    const it = DriveApp.getFoldersByName(FOLDER_NAME);
    folder = it.hasNext() ? it.next() : DriveApp.createFolder(FOLDER_NAME);
    folderId = folder.getId();
    props.setProperty('FOLDER_ID', folderId);
  }
  Logger.log('Ready! Folder "%s" ID = %s, URL = %s', FOLDER_NAME, folderId, folder.getUrl());
  return { folderId: folderId, url: folder.getUrl() };
}

function doGet() {
  return jsonResponse({ ok: true, service: 'H3H-Cam-Diagnostics', status: 'ready' });
}

function doPost(e) {
  try {
    if (!e || !e.postData || !e.postData.contents) {
      return jsonResponse({ ok: false, error: 'empty_body' });
    }
    const raw = e.postData.contents;
    if (raw.length > MAX_PAYLOAD_BYTES) {
      return jsonResponse({ ok: false, error: 'payload_too_large' });
    }

    // Валидируем структуру JSON (принимаем только дампы H3H Cam)
    let data;
    try {
      data = JSON.parse(raw);
    } catch (_) {
      return jsonResponse({ ok: false, error: 'invalid_json' });
    }
    if (!data || typeof data !== 'object' || (!data.androidDump && !data.windows && !data.cameraProps)) {
      return jsonResponse({ ok: false, error: 'invalid_schema' });
    }

    // Простой rate-limit и дедупликация по SHA256
    const cache = CacheService.getScriptCache();
    const digestBytes = Utilities.computeDigest(Utilities.DigestAlgorithm.SHA_256, raw, Utilities.Charset.UTF_8);
    const hashHex = digestBytes.map(b => ('0' + ((b + 256) % 256).toString(16)).slice(-2)).join('');
    const dupKey = 'dup_' + hashHex.slice(0, 24);
    if (cache.get(dupKey)) {
      return jsonResponse({ ok: true, deduplicated: true });
    }

    const hourBucket = 'rate_' + Utilities.formatDate(new Date(), 'UTC', 'yyyyMMddHH');
    const currentCount = parseInt(cache.get(hourBucket) || '0', 10);
    if (currentCount >= MAX_UPLOADS_PER_HOUR) {
      return jsonResponse({ ok: false, error: 'rate_limited' });
    }

    const props = PropertiesService.getScriptProperties();
    let folderId = props.getProperty('FOLDER_ID');
    if (!folderId) {
      folderId = setupFolder().folderId;
    }
    const folder = DriveApp.getFolderById(folderId);

    const source = sanitizeToken(data.source || 'client', 20);
    const dev = (data.androidDump && data.androidDump.device) || {};
    const mfr = sanitizeToken(dev.manufacturer || (data.cameraProps && data.cameraProps['ro.product.manufacturer']) || '', 24);
    const model = sanitizeToken(dev.model || (data.cameraProps && data.cameraProps['ro.product.model']) || 'pc', 32);
    const ts = Utilities.formatDate(new Date(), 'UTC', 'yyyyMMdd-HHmmss');
    const nameParts = ['camera-dump', source, mfr, model, ts].filter(Boolean);
    const fileName = nameParts.join('-') + '.json';

    const file = folder.createFile(fileName, raw, MimeType.PLAIN_TEXT);
    cache.put(dupKey, '1', 600);
    cache.put(hourBucket, String(currentCount + 1), 3600);

    return jsonResponse({ ok: true, fileName: fileName, fileId: file.getId() });
  } catch (err) {
    return jsonResponse({ ok: false, error: String(err && err.message ? err.message : err) });
  }
}

function sanitizeToken(value, maxLen) {
  return String(value || '')
    .replace(/[^A-Za-z0-9._-]/g, '_')
    .replace(/^_+|_+$/g, '')
    .slice(0, maxLen);
}

function jsonResponse(obj) {
  return ContentService
    .createTextOutput(JSON.stringify(obj))
    .setMimeType(ContentService.MimeType.JSON);
}
