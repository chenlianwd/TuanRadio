'use strict';

/**
 * Generates deterministic golden vector fixtures directly from the repository's
 * pinned Node proxy modules (NeteaseCloudMusicApi 4.32.0 and KuGouMusicApi 1.6.2 / bcf4b8a).
 *
 * All inputs are strictly synthetic. No real account credentials or session tokens
 * are read or written.
 */

const fs = require('fs');
const path = require('path');
const os = require('os');
const Module = require('module');
const zlib = require('zlib');

const REPO_ROOT = path.resolve(__dirname, '..', '..', '..');
const NETEASE_ROOT = path.join(REPO_ROOT, 'AIRadio.Desktop', 'server', 'node_modules', 'NeteaseCloudMusicApi');
const KUGOU_ROOT = path.join(REPO_ROOT, 'AIRadio.Desktop', 'server-kugou');
const FIXTURES_DIR = path.join(__dirname, '..', 'tests', 'AIRadio.NativeProviders.Tests', 'Fixtures');

fs.mkdirSync(FIXTURES_DIR, { recursive: true });

const SYNTHETIC_ANON_TOKEN = 'SYNTHETIC_ANON_MUSIC_A_001';

// Mutable hooks so modules that cache `const random = Math.random` / `const now = Date.now`
// at require-time still observe deterministic values.
const origDateNow = Date.now;
const origMathRandom = Math.random;
let activeNowFn = null;
let activeRandomFn = null;

function installGlobalClockAndRandomProxy() {
  Date.now = () => (activeNowFn ? activeNowFn() : origDateNow());
  Math.random = () => (activeRandomFn ? activeRandomFn() : origMathRandom());
}

function uninstallGlobalClockAndRandomProxy() {
  activeNowFn = null;
  activeRandomFn = null;
  Date.now = origDateNow;
  Math.random = origMathRandom;
}

function withDeterministicEnv(fixedNowMs, randomSeq, fn) {
  const prevNow = activeNowFn;
  const prevRandom = activeRandomFn;
  let idx = 0;
  activeNowFn = () => fixedNowMs;
  activeRandomFn = () => {
    const val = randomSeq[idx % randomSeq.length];
    idx += 1;
    return val;
  };
  try {
    return fn();
  } finally {
    activeNowFn = prevNow;
    activeRandomFn = prevRandom;
  }
}

async function withDeterministicEnvAsync(fixedNowMs, randomSeq, fn) {
  const prevNow = activeNowFn;
  const prevRandom = activeRandomFn;
  let idx = 0;
  activeNowFn = () => fixedNowMs;
  activeRandomFn = () => {
    const val = randomSeq[idx % randomSeq.length];
    idx += 1;
    return val;
  };
  try {
    return await fn();
  } finally {
    activeNowFn = prevNow;
    activeRandomFn = prevRandom;
  }
}

function computeWeapiSecretKey(randomSeq) {
  const base62 = 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789';
  let key = '';
  for (let i = 0; i < 16; i++) {
    key += base62.charAt(Math.round(randomSeq[i % randomSeq.length] * 61));
  }
  return key;
}

function generateNeteaseVectors() {
  const fixedNowMs = 1765400000123; // 2025-12-10T... synthetic fixed epoch ms
  const neteaseCrypto = require(path.join(NETEASE_ROOT, 'util', 'crypto'));
  const neteaseCryptoJs = require(path.join(REPO_ROOT, 'AIRadio.Desktop', 'server', 'node_modules', 'crypto-js'));

  const weapiSeq = [
    0.0, 0.05, 0.1, 0.15, 0.2, 0.25, 0.3, 0.35,
    0.4, 0.45, 0.5, 0.55, 0.6, 0.65, 0.7, 0.75,
  ];
  const expectedSecretKey = computeWeapiSecretKey(weapiSeq);

  const weapiPayload = {
    s: '夜曲 周杰伦',
    type: 1,
    limit: 20,
    offset: 0,
    e_r: false,
    csrf_token: 'synthetic_csrf_token_001',
  };

  const weapiResult = withDeterministicEnv(fixedNowMs, weapiSeq, () =>
    neteaseCrypto.weapi(weapiPayload),
  );

  const eapiUrl = '/api/song/enhance/player/url/v1';
  const eapiPayload = {
    ids: '[186016]',
    level: 'exhigh',
    encodeType: 'flac',
    e_r: false,
    header: {
      osver: 'Microsoft-Windows-10-Professional-build-19045-64bit',
      deviceId: '0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123',
      os: 'pc',
      appver: '3.1.17.204416',
      versioncode: '140',
      mobilename: '',
      buildver: '1765400000',
      resolution: '1920x1080',
      __csrf: 'synthetic_csrf_token_001',
      channel: 'netease',
      requestId: '1765400000123_0421',
      MUSIC_U: 'SYNTHETIC_MUSIC_U_001',
    },
  };
  const eapiResult = neteaseCrypto.eapi(eapiUrl, eapiPayload);

  // Encrypted eapi response (plain and gzipped)
  const sampleResponseJson = JSON.stringify({
    code: 200,
    data: [{ id: 186016, url: 'https://m701.music.126.net/synthetic/track.mp3', br: 320000, type: 'mp3' }],
  });
  const eapiPlainResHex = neteaseCrypto.aesEncrypt(sampleResponseJson, 'ecb', 'e82ckenh8dichen8', '', 'hex');
  const gzippedBuf = zlib.gzipSync(Buffer.from(sampleResponseJson, 'utf-8'));
  const eapiGzipResHex = neteaseCryptoJs.AES.encrypt(
    neteaseCryptoJs.enc.Hex.parse(gzippedBuf.toString('hex')),
    neteaseCryptoJs.enc.Utf8.parse('e82ckenh8dichen8'),
    { mode: neteaseCryptoJs.mode.ECB, padding: neteaseCryptoJs.pad.Pkcs7 },
  ).ciphertext.toString().toUpperCase();

  // Anonymous device ID encoding (same formula as register_anonimous.js)
  const syntheticDeviceId = '0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123';
  const ID_XOR_KEY_1 = '3go8&$8*3*3h0k(2)2';
  let xored = '';
  for (let i = 0; i < syntheticDeviceId.length; i++) {
    xored += String.fromCharCode(
      syntheticDeviceId.charCodeAt(i) ^ ID_XOR_KEY_1.charCodeAt(i % ID_XOR_KEY_1.length),
    );
  }
  const encodedIdHash = neteaseCryptoJs.enc.Base64.stringify(
    neteaseCryptoJs.MD5(neteaseCryptoJs.enc.Utf8.parse(xored)),
  );
  const anonUsername = neteaseCryptoJs.enc.Base64.stringify(
    neteaseCryptoJs.enc.Utf8.parse(`${syntheticDeviceId} ${encodedIdHash}`),
  );

  // Intercept axios inside NeteaseCloudMusicApi/util/request.js for request-level parity
  const captured = [];
  const origAxiosPath = require.resolve('axios', { paths: [NETEASE_ROOT] });
  const origAxiosCache = require.cache[origAxiosPath];
  const reqModulePath = path.join(NETEASE_ROOT, 'util', 'request.js');
  delete require.cache[reqModulePath];

  const fakeAxios = async (settings) => {
    captured.push({
      method: settings.method,
      url: settings.url,
      headers: { ...settings.headers },
      data: settings.data,
    });
    return {
      status: 200,
      headers: { 'set-cookie': [] },
      data: { code: 200 },
    };
  };
  require.cache[origAxiosPath] = {
    id: origAxiosPath,
    filename: origAxiosPath,
    loaded: true,
    exports: { default: fakeAxios },
  };

  // Fix WordArray.random so _ntes_nuid and NMTID are deterministic
  const origWordArrayRandom = neteaseCryptoJs.lib.WordArray.random;
  neteaseCryptoJs.lib.WordArray.random = (nBytes) => {
    const hex = (nBytes === 32 ? 'aa' : 'bb').repeat(nBytes);
    return neteaseCryptoJs.enc.Hex.parse(hex);
  };

  let createRequest;
  const fixedWnmcidRandom = [0.0, 0.04, 0.08, 0.12, 0.16, 0.20];
  const origReadFileSync = fs.readFileSync;
  fs.readFileSync = function patchedReadFileSync(filePath, ...rest) {
    if (typeof filePath === 'string' && path.basename(filePath) === 'anonymous_token') {
      return SYNTHETIC_ANON_TOKEN;
    }
    return origReadFileSync.call(fs, filePath, ...rest);
  };
  try {
    global.deviceId = syntheticDeviceId;
    createRequest = withDeterministicEnv(fixedNowMs, fixedWnmcidRandom, () => require(reqModulePath));
  } finally {
    fs.readFileSync = origReadFileSync;
  }

  const wnmcid = (() => {
    const chars = 'abcdefghijklmnopqrstuvwxyz';
    let s = '';
    for (let i = 0; i < 6; i++) s += chars.charAt(Math.floor(fixedWnmcidRandom[i] * chars.length));
    return `${s}.${fixedNowMs}.01.0`;
  })();

  const searchMod = require(path.join(NETEASE_ROOT, 'module', 'search.js'));
  const songUrlV1Mod = require(path.join(NETEASE_ROOT, 'module', 'song_url_v1.js'));
  const qrKeyMod = require(path.join(NETEASE_ROOT, 'module', 'login_qr_key.js'));
  const qrCheckMod = require(path.join(NETEASE_ROOT, 'module', 'login_qr_check.js'));
  const loginStatusMod = require(path.join(NETEASE_ROOT, 'module', 'login_status.js'));

  const baseCookieStr = 'MUSIC_U=SYNTHETIC_MUSIC_U_001; __csrf=synthetic_csrf_token_001';
  const reqRandomSeq = [0.421]; // requestId suffix -> 0421

  return (async () => {
    try {
      const requestVectors = {};

      // 1. /search (logged-in)
      captured.length = 0;
      await withDeterministicEnvAsync(fixedNowMs, reqRandomSeq, () =>
        searchMod({ keywords: '夜曲 周杰伦', limit: 20, cookie: baseCookieStr }, createRequest),
      );
      requestVectors.search = {
        input: { keywords: '夜曲 周杰伦', limit: 20, offset: 0, type: 1, cookie: baseCookieStr },
        expected: captured[0],
        decryptedParams: neteaseCrypto.eapiReqDecrypt(new URLSearchParams(captured[0].data).get('params')),
      };

      // 2. /song/url/v1 (exhigh)
      captured.length = 0;
      await withDeterministicEnvAsync(fixedNowMs, reqRandomSeq, () =>
        songUrlV1Mod({ id: '186016', level: 'exhigh', cookie: baseCookieStr }, createRequest),
      );
      requestVectors.songUrlV1 = {
        input: { id: '186016', level: 'exhigh', cookie: baseCookieStr },
        expected: captured[0],
        decryptedParams: neteaseCrypto.eapiReqDecrypt(new URLSearchParams(captured[0].data).get('params')),
      };

      // 3. /login/qr/key
      captured.length = 0;
      await withDeterministicEnvAsync(fixedNowMs, reqRandomSeq, () =>
        qrKeyMod({ cookie: '' }, createRequest),
      );
      requestVectors.loginQrKey = {
        input: { cookie: '' },
        expected: captured[0],
        decryptedParams: neteaseCrypto.eapiReqDecrypt(new URLSearchParams(captured[0].data).get('params')),
      };

      // 4. /login/qr/check
      captured.length = 0;
      await withDeterministicEnvAsync(fixedNowMs, reqRandomSeq, () =>
        qrCheckMod({ key: 'synthetic-qr-unikey-001', cookie: '' }, createRequest),
      );
      requestVectors.loginQrCheck = {
        input: { key: 'synthetic-qr-unikey-001', cookie: '' },
        expected: captured[0],
        decryptedParams: neteaseCrypto.eapiReqDecrypt(new URLSearchParams(captured[0].data).get('params')),
      };

      // 5. /login/status (weapi)
      captured.length = 0;
      await withDeterministicEnvAsync(fixedNowMs, weapiSeq, () =>
        loginStatusMod({ cookie: baseCookieStr }, createRequest),
      );
      requestVectors.loginStatus = {
        input: { cookie: baseCookieStr, weapiSecretKey: expectedSecretKey },
        expected: captured[0],
      };

      // 6. /register/anonimous (weapi)
      captured.length = 0;
      await withDeterministicEnvAsync(fixedNowMs, weapiSeq, () =>
        createRequest('/api/register/anonimous', { username: anonUsername }, { crypto: 'weapi', cookie: '' }),
      );
      requestVectors.registerAnonymous = {
        input: { deviceId: syntheticDeviceId, username: anonUsername, weapiSecretKey: expectedSecretKey },
        expected: captured[0],
      };

      return {
        baseline: {
          package: 'NeteaseCloudMusicApi',
          version: '4.32.0',
          generatedBy: 'tools/generate-golden-vectors.js',
        },
        deterministicContext: {
          fixedNowMs,
          buildVer: String(fixedNowMs).substring(0, 10),
          requestId: `${fixedNowMs}_0421`,
          deviceId: syntheticDeviceId,
          wnmcid,
          ntesNuid: 'aa'.repeat(32),
          nmtid: 'bb'.repeat(16),
          anonymousToken: SYNTHETIC_ANON_TOKEN,
          weapiSecretKey: expectedSecretKey,
        },
        crypto: {
          weapi: {
            secretKey: expectedSecretKey,
            payloadJson: JSON.stringify(weapiPayload),
            params: weapiResult.params,
            encSecKey: weapiResult.encSecKey,
          },
          eapi: {
            url: eapiUrl,
            payloadJson: JSON.stringify(eapiPayload),
            params: eapiResult.params,
          },
          eapiResponseDecrypt: {
            plainJson: sampleResponseJson,
            plainHex: eapiPlainResHex,
            gzipHex: eapiGzipResHex,
          },
          anonymousId: {
            deviceId: syntheticDeviceId,
            encodedHash: encodedIdHash,
            username: anonUsername,
          },
        },
        requests: requestVectors,
      };
    } finally {
      neteaseCryptoJs.lib.WordArray.random = origWordArrayRandom;
      delete require.cache[reqModulePath];
      if (origAxiosCache) {
        require.cache[origAxiosPath] = origAxiosCache;
      } else {
        delete require.cache[origAxiosPath];
      }
      delete global.deviceId;
    }
  })();
}

function clearKugouRequireCache() {
  for (const key of Object.keys(require.cache)) {
    if (key.startsWith(KUGOU_ROOT)) {
      delete require.cache[key];
    }
  }
}

async function generateKugouVectors() {
  const fixedNowMs = 1765400000123;
  const fixedNowSec = Math.floor(fixedNowMs / 1000);
  const origPlatform = process.env.platform;

  const syntheticGuid = '0123456789abcdef0123456789abcdef';
  const syntheticDev = 'ABCDEF1234';
  const syntheticMac = '02:00:00:00:00:00';
  const syntheticWebgl = '1234567890123456789';
  const syntheticToken = 'SYNTHETIC_KG_TOKEN_001';
  const syntheticUserId = '1000001';
  const syntheticDfid = 'SYNTHDFID000000000000001';
  const syntheticAuth = 'SYNTHETIC_KG_AUTH_001';
  const syntheticHash = 'AABBCCDDEEFF00112233445566778899';

  const modes = ['standard', 'lite'];
  const cryptoByMode = {};

  for (const mode of modes) {
    if (mode === 'lite') {
      process.env.platform = 'lite';
    } else {
      delete process.env.platform;
    }
    clearKugouRequireCache();

    const kgCrypto = require(path.join(KUGOU_ROOT, 'util', 'crypto'));
    const kgHelper = require(path.join(KUGOU_ROOT, 'util', 'helper'));
    const kgUtil = require(path.join(KUGOU_ROOT, 'util', 'util'));
    const kgConfig = require(path.join(KUGOU_ROOT, 'util', 'config.json'));

    const mid = kgUtil.calculateMid(syntheticGuid);
    const sigParams = {
      appid: mode === 'lite' ? kgConfig.liteAppid : kgConfig.appid,
      clienttime: fixedNowSec,
      clientver: mode === 'lite' ? kgConfig.liteClientver : kgConfig.clientver,
      dfid: syntheticDfid,
      keyword: '夜曲 周杰伦',
      mid,
      page: 1,
      pagesize: 20,
      platform: 'AndroidFilter',
      token: syntheticToken,
      userid: syntheticUserId,
      uuid: '-',
    };
    const sigBody = JSON.stringify({ listid: '42', page: 1, pagesize: 30 });

    const webParams = {
      appid: 1001,
      plat: 4,
      qrcode_txt: `https://h5.kugou.com/apps/loginQRCode/html/index.html?appid=${mode === 'lite' ? kgConfig.liteAppid : kgConfig.appid}&`,
      srcappid: kgConfig.srcappid,
      type: 1,
      dfid: '-',
      mid,
      uuid: '-',
      clientver: mode === 'lite' ? kgConfig.liteClientver : kgConfig.clientver,
      clienttime: fixedNowSec,
    };

    const registerSigParams = {
      mid,
      userid: syntheticUserId,
      clienttime: fixedNowSec,
      platid: 1,
    };

    const fixedTempKey = 'abcd1234efgh5678';
    const fixedAesKey = '90b8382a1bb4ccdcf063102053fd75b8';
    const fixedAesIv = 'f063102053fd75b8';
    const aesFixedPlain = JSON.stringify({ clienttime: fixedNowSec, token: syntheticToken });
    const aesFixedCipher = kgCrypto.cryptoAesEncrypt(aesFixedPlain, { key: fixedAesKey, iv: fixedAesIv });
    const aesDerivedPlain = JSON.stringify({ token: syntheticToken, userid: syntheticUserId });
    const aesDerivedCipher = kgCrypto.cryptoAesEncrypt(aesDerivedPlain, { key: fixedTempKey });

    const rsaPlain = JSON.stringify({ clienttime_ms: fixedNowMs, key: fixedTempKey });
    const rsaRawHex = kgCrypto.cryptoRSAEncrypt(rsaPlain);

    // playlistAesEncrypt uses randomString(6).toLowerCase() -> drive deterministic Math.random
    const playlistSeq = [0.05, 0.15, 0.25, 0.35, 0.45, 0.55];
    const playlistPlain = JSON.stringify({ brand: 'Redmi', device: 'marble', uuid: syntheticGuid });
    const playlistEnc = withDeterministicEnv(fixedNowMs, playlistSeq, () =>
      kgCrypto.playlistAesEncrypt(playlistPlain),
    );

    cryptoByMode[mode] = {
      appid: mode === 'lite' ? kgConfig.liteAppid : kgConfig.appid,
      clientver: mode === 'lite' ? kgConfig.liteClientver : kgConfig.clientver,
      mid,
      signatureAndroidNoBody: kgHelper.signatureAndroidParams(sigParams, ''),
      signatureAndroidWithBody: kgHelper.signatureAndroidParams(sigParams, sigBody),
      signatureWeb: kgHelper.signatureWebParams(webParams),
      signatureRegister: kgHelper.signatureRegisterParams(registerSigParams),
      signKey: kgHelper.signKey(syntheticHash.toLowerCase(), mid, syntheticUserId, mode === 'lite' ? kgConfig.liteAppid : kgConfig.appid),
      signParamsKey: kgHelper.signParamsKey(String(fixedNowSec)),
      sigParams,
      sigBody,
      webParams,
      registerSigParams,
      aesFixed: {
        plainJson: aesFixedPlain,
        key: fixedAesKey,
        iv: fixedAesIv,
        cipherHex: aesFixedCipher,
      },
      aesDerived: {
        plainJson: aesDerivedPlain,
        tempKey: fixedTempKey,
        cipherHex: aesDerivedCipher,
      },
      rsaRaw: {
        plainJson: rsaPlain,
        cipherHex: rsaRawHex,
      },
      playlistAes: {
        plainJson: playlistPlain,
        key: playlistEnc.key,
        cipherBase64: playlistEnc.str,
      },
    };
  }

  // Request-level parity capture in Standard mode (desktop default)
  delete process.env.platform;
  clearKugouRequireCache();

  const kgUtil = require(path.join(KUGOU_ROOT, 'util', 'util'));
  const kgCrypto = require(path.join(KUGOU_ROOT, 'util', 'crypto'));
  const mid = kgUtil.calculateMid(syntheticGuid);

  const captured = [];
  const origAxiosPath = require.resolve('axios', { paths: [KUGOU_ROOT] });
  const origAxiosCache = require.cache[origAxiosPath];

  let nextAxiosResponseFactory = () => ({ status: 200, headers: {}, data: { status: 1, data: {} } });

  const fakeAxios = async (reqOpts) => {
    const serializedData = Buffer.isBuffer(reqOpts.data)
      ? reqOpts.data.toString('utf8')
      : typeof reqOpts.data === 'object' && reqOpts.data !== null
      ? JSON.stringify(reqOpts.data)
      : reqOpts.data || '';
    captured.push({
      method: String(reqOpts.method || 'GET').toUpperCase(),
      baseURL: reqOpts.baseURL,
      url: reqOpts.url,
      params: { ...(reqOpts.params || {}) },
      headers: Object.fromEntries(
        Object.entries(reqOpts.headers || {}).map(([k, v]) => [k, String(v)]),
      ),
      data: serializedData,
    });
    return nextAxiosResponseFactory(reqOpts);
  };

  require.cache[origAxiosPath] = {
    id: origAxiosPath,
    filename: origAxiosPath,
    loaded: true,
    exports: fakeAxios,
  };

  const { createRequest } = require(path.join(KUGOU_ROOT, 'util', 'request'));

  const baseCookie = {
    dfid: syntheticDfid,
    token: syntheticToken,
    userid: syntheticUserId,
    auth: syntheticAuth,
    KUGOU_API_MID: mid,
    KUGOU_API_GUID: syntheticGuid,
    KUGOU_API_DEV: syntheticDev,
    KUGOU_API_MAC: syntheticMac,
    KUGOU_API_WEBGL: syntheticWebgl,
  };

  const unauthCookie = {
    KUGOU_API_MID: mid,
    KUGOU_API_GUID: syntheticGuid,
    KUGOU_API_DEV: syntheticDev,
    KUGOU_API_MAC: syntheticMac,
    KUGOU_API_WEBGL: syntheticWebgl,
  };

  const randomSeq = [
    0.05, 0.1, 0.15, 0.2, 0.25, 0.3, 0.35, 0.4,
    0.45, 0.5, 0.55, 0.6, 0.65, 0.7, 0.75, 0.8,
  ];
  const expectedTempKey16 = withDeterministicEnv(fixedNowMs, randomSeq, () =>
    kgUtil.randomString(16).toLowerCase(),
  );
  const expectedPlaylistKey6 = withDeterministicEnv(fixedNowMs, randomSeq, () =>
    kgUtil.randomString(6).toLowerCase(),
  );

  try {
    const requestVectors = {};

    // 1. /search
    captured.length = 0;
    await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'search'))(
        { keywords: '夜曲 周杰伦', page: 1, pagesize: 20, cookie: baseCookie },
        createRequest,
      ),
    );
    requestVectors.search = {
      input: { keywords: '夜曲 周杰伦', page: 1, pagesize: 20 },
      expected: captured[0],
    };

    // 2. /song/url
    captured.length = 0;
    await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'song_url'))(
        { hash: syntheticHash, quality: '128', album_id: '12345', album_audio_id: '67890', cookie: baseCookie },
        createRequest,
      ),
    );
    requestVectors.songUrl = {
      input: { hash: syntheticHash, quality: '128', album_id: 12345, album_audio_id: 67890 },
      expected: captured[0],
    };

    // 3. /song/url/auth/merge (2 sequential requests: song_auth + song_url_auth)
    captured.length = 0;
    let mergeStep = 0;
    nextAxiosResponseFactory = () => {
      mergeStep += 1;
      if (mergeStep === 1) {
        return {
          status: 200,
          headers: {},
          data: { status: 1, data: { auth: 'SYNTHETIC_TRACK_AUTH_999', open_time: 1765400001 } },
        };
      }
      return {
        status: 200,
        headers: {},
        data: { status: 1, url: ['https://fs.open.kugou.com/synthetic.mp3'] },
      };
    };
    await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'song_url_auth_merge'))(
        { hash: syntheticHash, quality: '128', album_id: '12345', album_audio_id: '67890', cookie: baseCookie },
        createRequest,
      ),
    );
    nextAxiosResponseFactory = () => ({ status: 200, headers: {}, data: { status: 1, data: {} } });
    requestVectors.songAuth = {
      input: { hash: syntheticHash, album_audio_id: 67890, auth: syntheticAuth },
      expected: captured[0],
    };
    requestVectors.songUrlAuth = {
      input: {
        hash: syntheticHash,
        quality: '128',
        album_id: 12345,
        album_audio_id: 67890,
        trackAuth: 'SYNTHETIC_TRACK_AUTH_999',
        openTime: 1765400001,
      },
      expected: captured[1],
    };

    // 4. /playlist/track/all/new
    captured.length = 0;
    await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'playlist_track_all_new'))(
        { listid: '987654', page: 2, pagesize: 30, cookie: baseCookie },
        createRequest,
      ),
    );
    requestVectors.playlistTracks = {
      input: { listid: '987654', page: 2, pagesize: 30 },
      expected: captured[0],
    };

    // 5. /user/playlist
    captured.length = 0;
    await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'user_playlist'))(
        { page: 1, pagesize: 30, cookie: baseCookie },
        createRequest,
      ),
    );
    requestVectors.userPlaylist = {
      input: { page: 1, pagesize: 30 },
      expected: captured[0],
    };

    // 6. /login/qr/key
    captured.length = 0;
    await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'login_qr_key'))(
        { cookie: unauthCookie },
        createRequest,
      ),
    );
    requestVectors.loginQrKey = {
      input: {},
      expected: captured[0],
    };

    // 7. /login/qr/check
    captured.length = 0;
    await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'login_qr_check'))(
        { key: 'synthetic-kg-qrcode-001', cookie: unauthCookie },
        createRequest,
      ),
    );
    requestVectors.loginQrCheck = {
      input: { key: 'synthetic-kg-qrcode-001' },
      expected: captured[0],
    };

    // 8. /login/token
    captured.length = 0;
    const encryptedSecuParams = kgCrypto.cryptoAesEncrypt(
      JSON.stringify({ token: 'SYNTHETIC_REFRESHED_TOKEN', t1: 'SYNTHETIC_T1_VAL' }),
      { key: expectedTempKey16 },
    );
    nextAxiosResponseFactory = () => ({
      status: 200,
      headers: {},
      data: {
        status: 1,
        data: {
          userid: 1000001,
          vip_type: 6,
          vip_token: 'SYNTHETIC_VIP_TOKEN',
          secu_params: encryptedSecuParams,
        },
      },
    });
    const loginTokenResult = await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'login_token'))(
        { cookie: baseCookie },
        createRequest,
      ),
    );
    nextAxiosResponseFactory = () => ({ status: 200, headers: {}, data: { status: 1, data: {} } });
    requestVectors.loginToken = {
      input: { tempKey: expectedTempKey16 },
      expected: captured[0],
      sampleEncryptedSecuParams: encryptedSecuParams,
      expectedMergedData: loginTokenResult.body.data,
    };

    // 9. /register/dev
    captured.length = 0;
    const sampleRegisterRespPlain = JSON.stringify({ status: 1, data: { dfid: 'SYNTHETIC_NEW_DFID_888' } });
    const regKeyMd5 = kgCrypto.cryptoMd5(expectedPlaylistKey6);
    const kgCryptoJs = require(path.join(KUGOU_ROOT, 'node_modules', 'crypto-js'));
    const encryptedRegRespBase64 = kgCryptoJs.AES.encrypt(
      kgCryptoJs.enc.Utf8.parse(sampleRegisterRespPlain),
      kgCryptoJs.enc.Utf8.parse(regKeyMd5.substring(0, 16)),
      {
        iv: kgCryptoJs.enc.Utf8.parse(regKeyMd5.substring(16, 32)),
        mode: kgCryptoJs.mode.CBC,
        padding: kgCryptoJs.pad.Pkcs7,
      },
    ).ciphertext.toString(kgCryptoJs.enc.Base64);
    const encryptedRegRespBuf = Buffer.from(encryptedRegRespBase64, 'base64');

    nextAxiosResponseFactory = () => ({
      status: 200,
      headers: {},
      data: encryptedRegRespBuf,
    });
    const registerDevResult = await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'register_dev'))(
        { cookie: baseCookie },
        createRequest,
      ),
    );
    nextAxiosResponseFactory = () => ({ status: 200, headers: {}, data: { status: 1, data: {} } });
    requestVectors.registerDev = {
      input: { playlistAesKey: expectedPlaylistKey6 },
      expected: captured[0],
      sampleEncryptedResponseBase64: encryptedRegRespBase64,
      expectedDecryptedResponse: registerDevResult.body,
    };

    // 10. /user/detail
    captured.length = 0;
    await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'user_detail'))(
        { cookie: baseCookie },
        createRequest,
      ),
    );
    requestVectors.userDetail = {
      input: {},
      expected: captured[0],
    };

    // 11. /user/vip/detail
    captured.length = 0;
    await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'user_vip_detail'))(
        { cookie: baseCookie },
        createRequest,
      ),
    );
    requestVectors.userVipDetail = {
      input: {},
      expected: captured[0],
    };

    // 12. /user/verify
    captured.length = 0;
    await withDeterministicEnvAsync(fixedNowMs, randomSeq, () =>
      require(path.join(KUGOU_ROOT, 'module', 'user_verify'))(
        { cookie: baseCookie },
        createRequest,
      ),
    );
    requestVectors.userVerify = {
      input: {},
      expected: captured[0],
    };

    return {
      baseline: {
        package: 'KuGouMusicApi',
        version: '1.6.2',
        commit: 'bcf4b8af1c4c514b8c15fc1233b03d5b4377aab5',
        generatedBy: 'tools/generate-golden-vectors.js',
      },
      deterministicContext: {
        fixedNowMs,
        fixedNowSec,
        guid: syntheticGuid,
        mid,
        dev: syntheticDev,
        mac: syntheticMac,
        webgl: syntheticWebgl,
        token: syntheticToken,
        userid: syntheticUserId,
        dfid: syntheticDfid,
        auth: syntheticAuth,
        hash: syntheticHash,
      },
      cryptoByMode,
      requests: requestVectors,
    };
  } finally {
    if (origPlatform === undefined) {
      delete process.env.platform;
    } else {
      process.env.platform = origPlatform;
    }
    clearKugouRequireCache();
    if (origAxiosCache) {
      require.cache[origAxiosPath] = origAxiosCache;
    } else {
      delete require.cache[origAxiosPath];
    }
  }
}

(async () => {
  installGlobalClockAndRandomProxy();
  try {
    const netease = await generateNeteaseVectors();
    fs.writeFileSync(
      path.join(FIXTURES_DIR, 'netease-golden.json'),
      JSON.stringify(netease, null, 2) + '\n',
      'utf-8',
    );

    const kugou = await generateKugouVectors();
    fs.writeFileSync(
      path.join(FIXTURES_DIR, 'kugou-golden.json'),
      JSON.stringify(kugou, null, 2) + '\n',
      'utf-8',
    );

    console.log('Generated netease-golden.json and kugou-golden.json successfully.');
  } finally {
    uninstallGlobalClockAndRandomProxy();
  }
})().catch((err) => {
  console.error(err);
  process.exit(1);
});
