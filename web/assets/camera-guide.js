// EventStudio phone camera page: the guided tour's steps and rules, without the page (D-138). camera.js runs the tour;
// the unit tests (tests/web/camera-guide.test.mjs, run by `dotnet test`) check the rules without a phone.
// Each step reads a snapshot of the camera page:
//   s = { cam (camera on), state ('scheduled'|'live'|'paused'|'ended'), immersive (picture fills the screen, every
//         button in the Controls menu), menu (that menu is open), wide (phone sideways), preflight (the check before
//         Go live is showing), home (there is a way back to the control page), health (the health light shows) }
// A step: id, target (CSS selector, '' = no highlight), inMenu (the target lives in the Controls menu), title, text,
// and three rules: skip (does not apply now), wait (Next waits for something to happen), done (it happened: move on).
(function (root, make) {
  var api = make();
  if (typeof module === 'object' && module.exports) module.exports = api; else root.EsCameraGuide = api;
})(this, function () {
  'use strict';
  var G = {};
  var onAir = function (s) { return s.state === 'live' || s.state === 'paused'; };
  var ended = function (s) { return s.state === 'ended'; };

  G.STEPS = [
    { id: 'welcome', target: '', title: 'Let\'s get this phone filming',
      text: function () {
        return 'This guide takes you from here to live, one tap at a time, and you can tap the highlighted buttons ' +
          'while it is open. First: plug the phone into a charger or power bank, use good Wi-Fi or strong mobile ' +
          'data, and put the phone on a tripod or stand.';
      } },
    { id: 'rotate', target: '.stage', title: 'Turn the phone sideways', skip: ended,
      done: function (s) { return s.wide; },
      text: function (s) {
        if (s.wide) return '✓ The phone is sideways. Keep it that way: guests watch a wide picture.';
        return 'Turn the phone sideways (landscape): guests watch a wide picture. If the screen does not turn, switch ' +
          'off rotation lock: iPhone: swipe down for Control Center and tap 🔒. Android: swipe down and turn on Auto-rotate.';
      } },
    { id: 'role', target: '#role', inMenu: true, title: 'Main or backup camera?', skip: ended,
      text: function () {
        return 'Leave Main camera on the phone that films. A second phone can be the Backup camera: it waits, and ' +
          'goes on air by itself if the main phone stops sending.';
      } },
    { id: 'tools', target: '.tools', inMenu: true, title: 'Your camera settings', skip: ended,
      text: function () {
        return '⟲ Front / Back swaps the camera. 🎙 turns the microphone on or off. 720p or 1080p sets the quality ' +
          '(or EventStudio sets it). Tick Music for live music or speeches through speakers. 💬 Chat shows guests\' ' +
          'messages. Some phones also show zoom, a light and focus lock. You can change these any time.';
      } },
    { id: 'start', target: '#camera-toggle', inMenu: true, title: 'Start the camera', skip: ended,
      wait: function (s) { return !s.cam; }, done: function (s) { return s.cam; },
      text: function (s) {
        if (s.cam) return '✓ The camera is on.';
        return 'Tap Start camera. When the phone asks, tap Allow for the camera and the microphone. (Blocked by ' +
          'mistake? Allow them in the browser\'s site settings and reload.)';
      } },
    { id: 'picture', target: '.stage', title: 'Check the picture', skip: function (s) { return ended(s) || !s.cam; },
      text: function (s) {
        return 'Is everyone in frame, steady and bright enough? ' + (s.immersive
          ? 'The picture now fills the screen. Tap it any time to show the top bar: Controls holds every button. ' +
            'The bar hides by itself after a few seconds.'
          : 'The green bar at the side shows how loud the microphone hears the room.');
      } },
    // While the check before Go live shows, the page hides the guide: that check explains itself.
    { id: 'golive', target: '#go-live', inMenu: true, title: 'Go live', skip: ended,
      done: onAir,
      text: function (s) {
        if (onAir(s)) return '✓ You are live.';
        if (!s.cam) return 'Start the camera first, then Go live unlocks.';
        return 'Ready? Tap ● Go live. A check of up to 20 s looks at upload speed, battery, screen and network (amber ' +
          'or red? read the line, e.g. plug in the charger); then you confirm. Guests see you within seconds. ' +
          'Not time yet? Tap Next, and open this guide again with ? when you go live.';
      } },
    { id: 'health', target: '#health', title: 'The health light', skip: function (s) { return ended(s) || !onAir(s) || !s.health; },
      text: function () {
        return 'This light shows what guests see. Green: all good. Amber: guests may see stutters; check the signal. ' +
          'Red: guests do not see the video. Tap it for the details.';
      } },
    { id: 'pause', target: '#pause', inMenu: true, title: 'Taking a break', skip: function (s) { return !onAir(s); },
      text: function () {
        return 'Be right back shows guests a pause screen and mutes the sound; Back live returns. Use it for breaks ' +
          'instead of Stop camera: it comes back much faster.';
      } },
    { id: 'end', target: '#end', inMenu: true, title: 'When it is over', skip: function (s) { return !onAir(s); },
      text: function () {
        return 'Tap End event when the event is over. It ends for everyone and cannot be undone; guests then see ' +
          'the replay, if it is on.';
      } },
    { id: 'control', target: '#host-link', title: 'Back to the control page', skip: function (s) { return !s.home; },
      text: function () {
        return '‹ Control takes you back to the control page. After the event, turn off the Studio PC there so it ' +
          'stops costing money.';
      } },
    { id: 'done', target: '#guide-btn', title: 'You\'re all set',
      text: function () {
        return 'Keep this page open and the screen on while filming. Open this guide again any time with ? at the top.';
      } }
  ];

  function val(x, s) { return typeof x === 'function' ? x(s) : x; }
  // The next step that applies, from i in direction dir (1 forward, -1 back); -1 when there is none.
  G.next = function (i, s, dir) {
    for (var j = i + dir; j >= 0 && j < G.STEPS.length; j += dir) if (!(G.STEPS[j].skip && G.STEPS[j].skip(s))) return j;
    return -1;
  };
  // The step as the page shows it now. A target in the Controls menu, while that menu is closed over a full-screen
  // picture, can't be seen: the ring goes to the Controls button instead, and the text says to open it.
  G.view = function (i, s) {
    var st = G.STEPS[i];
    if (!st) return null;
    var target = val(st.target, s) || '', text = st.text(s), viaMenu = false;
    if (st.inMenu && s.immersive && !s.menu && !s.preflight) {
      target = '#menu-btn';
      viaMenu = true;
      text = 'Tap Controls (top right) to open the menu. ' + text;
    }
    return {
      id: st.id, index: i, count: G.STEPS.length, target: target, viaMenu: viaMenu, title: st.title, text: text,
      wait: !!(st.wait && st.wait(s)), done: !!(st.done && st.done(s)), last: G.next(i, s, 1) < 0
    };
  };

  return G;
});
