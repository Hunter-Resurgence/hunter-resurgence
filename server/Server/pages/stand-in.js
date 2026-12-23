// Stand-in for the game's `hunter` object on the previous in-game page of the install (PreviousPage.cs; docs/server/current-build.md#previous-page).
// That page's script reads the game's answers as return values; the game now answers with promises. So what the route's page reads is asked first and kept, and only
// then are its style, texts and script added. Every other call goes to the game as it is. `page`: the tokens of the two files and the ids of the settings the options page reads.
(function (page) {
  "use strict";
  if (window.hrOwnPage) return; // the route has a page of this server's own (own-pages.js)
  var game = window.hunter, route = location.hash.slice(1).split("/")[0], has = Object.prototype.hasOwnProperty;
  var shared = ["getServer", "getLocale", "getAccessToken", "getAuthToken", "scenarioMode", "isSinglePlayer", "isHost", "getActiveLodgeId", "isTobiiConnected"];
  var onMap = ["getViewInfo", "getFastTravelData", "getDrawLines", "getShowPopups"];
  var teams = ["getPlayerList", "getGroupList", "getTimer", "getLocalPlayerGroup", "getPrivateGroupData"];
  var reads = {
    loading: ["getIngameEventName"],
    inventory: ["getInventory", "getActionMapForInventory", "getPlayerAtLodge", "getPlayerAtVehicle", "getScenarioSlotsWhitelist", "isLocal"],
    confirm_kill: ["getConfirmKillInfo"],
    options: ["getSliderSettings", "getActionMap"],
    fsm: onMap,
    fsm_spawn: onMap,
    admin: ["getPlayerList"],
    localteams: teams
  };
  // read again while the page is open: they change under it
  var polled = { fsm: ["getFastTravelData"], fsm_spawn: ["getFastTravelData"], localteams: teams };
  // the game's calls into the page after which the page reads again
  var readsFirst = { updateDrawLines: ["getDrawLines"], groupsUpdated: teams, updateView: ["getActionMap"], updateKeybinding: ["getActionMap"], overrideKeybinding: ["getActionMap"] };
  var keymapWrites = /^(mapAction|saveKeyMapping|cancelKeyMapping|overrideKeyMapping|resetActionMapToDefault)$/;
  var names = shared.concat(has.call(reads, route) ? reads[route] : []), kept = {};

  function parsed(value) {
    if (typeof value === "string" && /^\s*[\[{]/.test(value)) {
      try { return JSON.parse(value); } catch (e) { return value; }
    }
    return value;
  }

  function ask(name, arg) {
    return new Promise(function (done) {
      var giveUp = setTimeout(done, 4000); // a function the game never answers must not keep the page from showing
      function end() { clearTimeout(giveUp); done(); }
      Promise.resolve().then(function () { return arg === undefined ? game[name]() : game[name](arg); }).then(function (value) {
        if (value !== undefined) {
          value = parsed(value);
          if (name === "getTimer" && value && typeof value === "object") value = value.time; // the game gives {time, running}; the page reads the seconds
          kept[arg === undefined ? name : name + " " + arg] = value;
        }
        end();
      }, end);
    });
  }

  function askAll(list) { return Promise.all(list.map(function (name) { return ask(name); })); }

  // what the page wrote and may read back at once
  function wrote(name, args) {
    if (name === "saveSettingValues") [].concat(parsed(args[0])).forEach(function (s) { if (s) kept["getSettingValue " + s.setting_id] = s.setting_value; });
    else if (name === "setShowPopups") kept.getShowPopups = args[0];
    else if (name === "setPrivateGroupData") kept.getPrivateGroupData = args[0];
    else if (keymapWrites.test(name)) setTimeout(function () { ask("getActionMap"); }, 100);
  }

  var asked = [askAll(names)];
  if (route === "options") asked = asked.concat(page.settings.map(function (id) { return ask("getSettingValue", id); }));

  function standIn() {
    var getters = {};
    names.concat(route === "options" ? "getSettingValue" : []).forEach(function (name) { getters[name] = true; });
    window.hunter = new Proxy({}, {
      get: function (target, name) {
        if (has.call(getters, name)) return function (arg) {
          if (name === "getSettingValue") return kept[name + " " + arg];
          return name === "getAuthToken" && kept[name] === undefined ? kept.getAccessToken : kept[name];
        };
        var f = game && game[name];
        return typeof f !== "function" ? f : function () { wrote(name, arguments); return f.apply(game, arguments); };
      }
    });
    setInterval(function () { askAll(["getAccessToken", "getAuthToken"]); }, 30000);
    if (has.call(polled, route)) setInterval(function () { askAll(polled[route]); }, 1000);
  }

  // The game's calls into the page: the page sets them as `window.ewcallback`, or adds to it.
  var theirs = {}, early;
  function hand() {
    if (early === undefined || typeof theirs.setConfirmKillScore !== "function") return;
    var score = early;
    early = undefined;
    theirs.setConfirmKillScore(score);
  }
  // A scenery carcass has no score: the game's text for that is not shown as a score (as on the current page, Replay.TimerFix). A score pushed before the page listens is kept.
  function setConfirmKillScore(json) {
    var score = parsed(json);
    if (score && score.score === "No score: 0.0. CSS: 0.0") return;
    early = json;
    hand();
  }
  var calls = new Proxy({}, {
    get: function (target, name) {
      if (name === "setConfirmKillScore") return setConfirmKillScore;
      var f = theirs[name];
      if (typeof f !== "function" || !has.call(readsFirst, name)) return f;
      return function () {
        var args = arguments;
        askAll(readsFirst[name]).then(function () { f.apply(theirs, args); });
      };
    },
    set: function (target, name, value) {
      theirs[name] = value;
      hand();
      return true;
    }
  });
  Object.defineProperty(window, "ewcallback", {
    configurable: true,
    get: function () { return calls; },
    set: function (object) {
      if (object === calls) return;
      for (var key in theirs) if (!(key in object)) object[key] = theirs[key];
      theirs = object;
      hand();
    }
  });

  var strings = null;
  window.hunterSetLocale = function (s) { strings = s; };
  window.hunterGetLocale = function () { return strings; };
  window.hunter_domain = { "static": location.origin, map: location.origin + "/content/map/v7" };

  function style() {
    var link = document.createElement("link");
    link.rel = "stylesheet";
    link.href = "/previous/client.css?v=" + page.css;
    var done = new Promise(function (ok) { link.onload = link.onerror = ok; });
    document.head.insertBefore(link, document.head.querySelector("style")); // the server's fixes, in style tags, come after it
    return done;
  }

  function script(src) {
    return new Promise(function (ok, failed) {
      var element = document.createElement("script");
      element.src = src;
      element.onload = ok;
      element.onerror = failed;
      document.body.appendChild(element);
    });
  }

  function texts(code) { return script("/static/app/previous/locale/" + encodeURIComponent(code) + ".js"); }

  function start(styled) {
    Promise.all(asked).then(function () {
      standIn();
      var code = String(kept.getLocale || "en_us").toLowerCase();
      return Promise.all([styled, texts(code).catch(function () { return texts("en_us"); })]);
    }).then(function () { return script("/previous/client.js?v=" + page.js); });
  }

  // A hunt's start opens the loading page twice in a row: both loads must end at once (as FirstLoad does for the current page). A menu's load waits for its style.
  if (route === "loading") addEventListener("load", function () { setTimeout(function () { start(style()); }); });
  else {
    var styled = style();
    document.addEventListener("DOMContentLoaded", function () { start(styled); });
  }
})(__PAGE__);
