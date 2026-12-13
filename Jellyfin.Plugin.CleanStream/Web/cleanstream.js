/*
 * CleanStream's web script, added to Jellyfin's page by the Campground injector.
 *
 * Jellyfin's web player hands hls.js maxBufferLength = maxMaxBufferLength = 6 s whenever the bitrate cap is 25 Mbps
 * or more on Chrome, Edge or Firefox (jellyfin-web src/plugins/htmlVideoPlayer/plugin.js, setSrcWithHlsJs, the same
 * in 12.0 to 12.4). Six seconds of video is less than a phone handover or a Wi-Fi blip, so playback freezes. hls.js
 * already sizes its buffer by bitrate: min(max(8 * maxBufferSize / bitrate, maxBufferLength), maxMaxBufferLength),
 * with maxBufferSize 60 MB. Raising only the ceiling gives about 27 s at 17.6 Mbps and still 6 s at 120 Mbps, so
 * memory stays inside the 60 MB that the 6 s cap was protecting.
 *
 * jellyfin-web exposes neither hls.js nor the player on window: hls.js comes in as its own webpack chunk on the first
 * play. This script wraps webpack's chunk loader (through Campground.patch, so the brake undoes it), finds the hls.js
 * module when it loads, and hands Jellyfin a subclass that adjusts the config and reports what the player sees.
 *
 * It does nothing unless the server says this viewer is managed (client/config). Anything unexpected leaves Jellyfin
 * as it was: no Campground runtime, no webpack, hls.js already loaded, an exception, a refused config call.
 * Turn it off in the browser with ?campground=off:cleanstream.
 */
(function () {
  'use strict';

  var ID = 'cleanstream';
  var C = window.Campground;
  if (!C || typeof C.register !== 'function' || typeof C.patch !== 'function' || typeof C.ready !== 'function') {
    return;
  }
  if (!C.register(ID, { name: 'CleanStream', version: '1' })) {
    return;
  }

  var policy = null;      // { action, ladder: 'apply' | 'watch' | 'off', maxBufferSec, reportSec } from client/config
  var hook = null;        // the Campground.patch handle on webpack's chunk loader
  var found = false;      // hls.js has been wrapped

  // The buffer change.
  function action() {
    return policy && (policy.action === 'apply' || policy.action === 'watch') ? policy.action : 'off';
  }

  // Quality steps in the server's playlists (Streams/Ladder.cs).
  function ladder() {
    return policy && (policy.ladder === 'apply' || policy.ladder === 'watch') ? policy.ladder : 'off';
  }

  function active() {
    return action() !== 'off' || ladder() !== 'off';
  }

  // ── Config ──────────────────────────────────────────────────────────
  // ready() and the runtime's first 'user' event both fire on page load; one request answers both.
  var loading = false;
  function load() {
    if (loading) {
      return;
    }
    loading = true;
    C.api('CleanStream/client/config').then(function (c) {
      loading = false;
      policy = c || null;
      if (!active()) {
        unhook();
      } else {
        hookChunks();
      }
    }, function () {
      loading = false;
      policy = null;
      unhook();
    });
  }

  C.ready(function () { C.safe(ID, load); });
  if (typeof C.on === 'function') {
    C.on('user', function () { C.safe(ID, load); });
    // Asked again on every page change (at most every 5 s), so a setting changed on the dashboard reaches the next
    // play without reloading Jellyfin. Loading once per page load left a real test in Watch only after Mode was
    // set to On in the same tab.
    var lastRoute = 0;
    C.on('route', function () {
      var now = Date.now();
      if (now - lastRoute >= 5000) {
        lastRoute = now;
        C.safe(ID, load);
      }
    });
  }

  // ── Finding hls.js ──────────────────────────────────────────────────
  function hookChunks() {
    if (hook || found) {
      return;
    }
    var chunks = window.webpackChunk;
    if (!chunks || typeof chunks.push !== 'function') {
      return;
    }
    hook = C.patch(chunks, 'push', function (next) {
      return function (data) {
        if (!found && data && data[1] && typeof data[1] === 'object') {
          wrapFactories(data[1]);
        }
        return next.apply(this, arguments);
      };
    }, ID);
  }

  function unhook() {
    if (hook) {
      hook.remove();
      hook = null;
    }
  }

  function wrapFactories(modules) {
    Object.keys(modules).forEach(function (key) {
      var factory = modules[key];
      if (typeof factory !== 'function') {
        return;
      }
      modules[key] = function (module) {
        var result = factory.apply(this, arguments);
        if (!found && module) {
          C.safe(ID, function () {
            var ex = module.exports;
            if (isHls(ex) && active()) {
              module.exports = subclass(ex);
              found = true;
              unhook();
            }
          });
        }
        return result;
      };
    });
  }

  function isHls(ex) {
    return typeof ex === 'function' && ex.prototype && typeof ex.prototype.loadSource === 'function'
      && typeof ex.isSupported === 'function' && !!ex.DefaultConfig && !!ex.Events;
  }

  // ── The wrapped player ──────────────────────────────────────────────
  function plan(config) {
    var p = { config: config, action: action(), original: null, target: null };
    try {
      var original = config && typeof config.maxMaxBufferLength === 'number' ? config.maxMaxBufferLength : null;
      var target = Math.max(original || 0, (policy && policy.maxBufferSec) || 0);
      p.original = original;
      p.target = target;
      if (p.action === 'apply' && original !== null && original < target) {
        p.config = Object.assign({}, config, { maxMaxBufferLength: target });
      }
    } catch (e) {
      p.config = config;
    }
    return p;
  }

  function subclass(Hls) {
    // A class, not a function: hls.js is a class and its constructor can't be called without new.
    var Wrapped = class extends Hls {
      constructor(config) {
        var p = plan(config);
        super(p.config);
        var self = this;
        // Off now (another user signed in on this page since hls.js was wrapped): Jellyfin's player, unwatched.
        if (active()) {
          C.safe(ID, function () { watch(self, Hls, p); });
        }
      }

      loadSource(url) {
        var self = this;
        C.safe(ID, function () { seedEstimate(self, url); });
        return super.loadSource(url);
      }
    };
    return Wrapped;
  }

  // With quality steps in the playlist, hls.js starts from its default estimate of 500 kbps, which is the lowest step,
  // and climbs. Each climb restarts Jellyfin's FFmpeg, and the first estimates include that start, so it can stay low.
  // Seeding the estimate with the bitrate the app asked Jellyfin for (VideoBitrate + AudioBitrate in the master URL)
  // starts on the original, as without steps; hls.js steps down if the connection can't keep up.
  function seedEstimate(hls, url) {
    if (ladder() !== 'apply' || !('bandwidthEstimate' in hls)) {
      return;
    }
    var v = /[?&]VideoBitrate=(\d+)/i.exec(String(url || ''));
    var a = /[?&]AudioBitrate=(\d+)/i.exec(String(url || ''));
    var bps = (v ? Number(v[1]) : 0) + (a ? Number(a[1]) : 0);
    if (bps > 0) {
      hls.bandwidthEstimate = bps;
    }
  }

  // ── Reports ─────────────────────────────────────────────────────────
  function watch(hls, Hls, p) {
    var E = Hls.Events;
    var media = null;
    var waiting = 0;
    var errors = 0;
    var errorDetails = {};   // hls.js error name -> count; the bare count could not tell a buffer limit from a network retry
    var fatalError = null;
    var timer = null;

    function onWaiting() { waiting++; }

    hls.on(E.MEDIA_ATTACHED, function (_, d) {
      media = (d && d.media) || hls.media;
      if (media) {
        media.addEventListener('waiting', onWaiting);
      }
    });
    hls.on(E.ERROR, function (_, d) {
      errors++;
      if (d && typeof d.details === 'string' && /^[A-Za-z]{1,40}$/.test(d.details) && (errorDetails[d.details] || Object.keys(errorDetails).length < 10)) {
        errorDetails[d.details] = (errorDetails[d.details] || 0) + 1;
      }
      if (d && d.fatal && typeof d.details === 'string') {
        fatalError = d.details;
      }
    });
    hls.on(E.DESTROYING, function () {
      send();
      if (timer) { window.clearInterval(timer); }
      if (media) { media.removeEventListener('waiting', onWaiting); }
    });

    timer = window.setInterval(function () {
      if (media && !media.paused) {
        send();
      }
    }, Math.max(5, (policy && policy.reportSec) || 10) * 1000);

    function send() {
      C.safe(ID, function () {
        var ps = playSession(hls.url);
        if (!ps) {
          return;
        }
        var report = {
          playSessionId: ps,
          action: p.action,
          waiting: waiting,
          errors: errors,
          hlsVersion: String(Hls.version || '')
        };
        if (fatalError) { report.fatalError = fatalError; }
        if (Object.keys(errorDetails).length) { report.errorDetails = errorDetails; }
        if (hls.config && typeof hls.config.maxMaxBufferLength === 'number') { report.maxBufferSec = hls.config.maxMaxBufferLength; }
        if (typeof p.target === 'number') { report.targetBufferSec = p.target; }
        if (typeof hls.bandwidthEstimate === 'number' && isFinite(hls.bandwidthEstimate)) { report.bandwidthBps = Math.round(hls.bandwidthEstimate); }
        var level = hls.levels && hls.levels[hls.currentLevel];
        if (level && typeof level.bitrate === 'number') { report.levelBitrate = level.bitrate; }
        if (media) {
          var ahead = bufferAhead(media);
          if (ahead !== null) { report.bufferAheadSec = Math.round(ahead * 10) / 10; }
          var q = typeof media.getVideoPlaybackQuality === 'function' ? media.getVideoPlaybackQuality() : null;
          if (q && typeof q.droppedVideoFrames === 'number') { report.droppedFrames = q.droppedVideoFrames; }
        }
        C.api('CleanStream/client/report', { method: 'POST', body: report }).then(null, function () { /* the next one will do */ });
      });
    }
  }

  function playSession(url) {
    var m = /[?&]PlaySessionId=([A-Za-z0-9-]{1,64})/i.exec(String(url || ''));
    return m ? m[1] : null;
  }

  function bufferAhead(media) {
    var t = media.currentTime;
    var b = media.buffered;
    for (var i = 0; b && i < b.length; i++) {
      if (b.start(i) <= t + 0.1 && b.end(i) >= t) {
        return Math.max(0, b.end(i) - t);
      }
    }
    return b ? 0 : null;
  }
})();
