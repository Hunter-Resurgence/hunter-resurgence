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
  var polled = { fsm: ["getFastTravelData"], fsm_spawn: ["getFastTravelData"], localteams: teams, options: ["isTobiiConnected"] };
  // what a route's page is built from: asked again when the game does not give it, and without it the page is not started
  var needed = { inventory: ["getInventory"], confirm_kill: ["getConfirmKillInfo"], options: ["getSliderSettings", "getActionMap"], fsm: ["getViewInfo"], fsm_spawn: ["getViewInfo"],
    admin: ["getPlayerList"], localteams: ["getPlayerList", "getGroupList"] };
  var main = has.call(needed, route) ? needed[route] : [];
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

  // When a token's life ends, on the page's own steady clock: its whole life (`exp` - `iat`) after it came to the page. The PC's wall clock is not trusted: it may be minutes wrong.
  var ends = {};
  function lifeEnd(token) {
    try {
      var claims = JSON.parse(atob(String(token).split(".")[1].replace(/-/g, "+").replace(/_/g, "/")));
      return performance.now() + (claims.exp - claims.iat || 900) * 1000;
    } catch (e) { return Infinity; } // not a token that says its life
  }

  // a token past its life is not handed to the page: the call that needs it fails, and the player is told until the game gives a new one
  function token(name) {
    var value = kept[name];
    if (value === undefined || !(performance.now() >= ends[value])) return value;
    ask(name);
    tell("the game gave no new token in the old one's life", "token");
  }

  function leave() {
    if (route === "confirm_kill") game.exitConfirmKill(false);
    else game.resumeGame();
  }

  // One message over the page, with the way back to the game. `shown`: "waiting" for the game, or why the player was told ("token", "lost").
  var box = null, shown = "";
  function hide() {
    if (box) box.remove();
    box = null;
    shown = "";
  }
  function show(kind, message) {
    hide();
    var back = document.createElement("button");
    box = document.createElement("div");
    shown = kind;
    box.style.cssText = "position:fixed;top:60px;left:50%;transform:translateX(-50%);z-index:99999;padding:15px 20px;border:1px solid " + (kind === "waiting" ? "#666" : "#f9560d") + ";border-radius:3px;background:#262626;color:#fff;font:14px Roboto,Arial,sans-serif;text-align:center";
    box.textContent = message;
    back.type = "button";
    back.style.cssText = "display:block;margin:10px auto 0;padding:5px 12px;cursor:pointer";
    back.textContent = (strings && strings.cli_resume_game) || "Resume game";
    back.addEventListener("click", leave);
    box.appendChild(back);
    document.body.appendChild(box);
  }
  // the failure's message and one line in the browser's log
  function tell(why, kind) {
    if (shown === "token" || shown === "lost" || shown === "refused") return;
    console.warn("in-game page: " + why);
    show(kind, (strings && strings.hun_web_gui_error) || "Something went wrong.");
  }

  function ask(name, arg) {
    return new Promise(function (done) {
      var giveUp = setTimeout(done, 4000); // a function the game never answers must not keep the page from showing
      function end() { clearTimeout(giveUp); done(); }
      Promise.resolve().then(function () { return arg === undefined ? game[name]() : game[name](arg); }).then(function (value) {
        if (value !== undefined) {
          value = parsed(value);
          if (name === "getTimer" && value && typeof value === "object") value = value.time; // the game gives {time, running}; the page reads the seconds
          if ((name === "getAccessToken" || name === "getAuthToken") && !(value in ends)) {
            ends[value] = lifeEnd(value);
            if (shown === "token") hide(); // a new one: the game is back
          }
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

  var pending = names.map(function (name) { return ask(name); }), asked = [Promise.all(pending)];
  if (route === "options") asked = asked.concat(page.settings.map(function (id) { return ask("getSettingValue", id); }));

  function standIn() {
    var getters = {};
    names.concat(route === "options" ? "getSettingValue" : []).forEach(function (name) { getters[name] = true; });
    window.hunter = new Proxy({}, {
      get: function (target, name) {
        if (has.call(getters, name)) return function (arg) {
          if (name === "getSettingValue") return kept[name + " " + arg];
          if (name === "getAccessToken") return token(name);
          if (name === "getAuthToken") return token(kept[name] === undefined ? "getAccessToken" : name);
          return kept[name];
        };
        var f = game && game[name];
        return typeof f !== "function" ? f : function () { wrote(name, arguments); return f.apply(game, arguments); };
      }
    });
    setInterval(function () { askAll(["getAccessToken", "getAuthToken"]); }, 30000);
    watchRefusals();
    if (has.call(polled, route)) setInterval(function () { askAll(polled[route]); }, 1000);
  }

  // The page says nothing when the server refuses its token (a save then does nothing): the player is told, with the way back to the game.
  function watchRefusals() {
    var request = window.XMLHttpRequest;
    if (!request) return;
    var send = request.prototype.send;
    function answered() {
      var refused = this.status === 401;
      try { refused = refused || /"errorCode"\s*:\s*5\b/.test(this.responseText); } catch (e) { } // an answer that is no text
      if (!refused) return;
      askAll(["getAccessToken", "getAuthToken"]);
      tell("the server refused the token", "refused"); // it stays: the page does not try the save again
    }
    request.prototype.send = function () {
      this.addEventListener("load", answered);
      return send.apply(this, arguments);
    };
  }

  // The game's calls into the page: the page sets them as `window.ewcallback`, or adds to it.
  // until the page's script runs, the game's own key (`closeRequest`) closes a page that waits for its answers
  var theirs = main.length ? { closeRequest: leave } : {}, early;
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

  function unanswered(list) { return list.filter(function (name) { return kept[name] === undefined; }); }

  function again(times) {
    var list = unanswered(main);
    if (!list.length || !times) return Promise.resolve();
    return new Promise(function (ok) { setTimeout(ok, 500); }).then(function () { return askAll(list); }).then(function () { return again(times - 1); });
  }

  function wait() { show("waiting", (strings && strings.hr_loading) || "Loading..."); }

  function start(styled) {
    // the language's texts are read as soon as the game says the language; without any the page still starts, with its keys
    var worded = pending[names.indexOf("getLocale")].then(function () {
      var code = String(kept.getLocale || "en_us").toLowerCase();
      return texts(code).catch(function () { return texts("en_us"); }).catch(function () { console.warn("in-game page: no texts"); });
    });
    // most answers come at once: the waiting message is only for a game that takes its time
    var late = main.length && setTimeout(wait, 500);
    worded.then(function () { if (shown === "waiting") wait(); });
    Promise.all(asked).then(function () { return again(2); }).then(function () {
      standIn();
      return Promise.all([styled, worded]);
    }).then(function () {
      clearTimeout(late);
      var lost = unanswered(main);
      if (lost.length) return tell("the game gave no " + lost.join(", "), "lost");
      if (shown === "waiting") hide();
      if (theirs.closeRequest === leave) delete theirs.closeRequest;
      return script("/previous/client.js?v=" + page.js);
    });
  }

  // A hunt's start opens the loading page twice in a row: both loads must end at once (as FirstLoad does for the current page). A menu's load waits for its style.
  if (route === "loading") addEventListener("load", function () { setTimeout(function () { start(style()); }); });
  else {
    var styled = style();
    document.addEventListener("DOMContentLoaded", function () { start(styled); });
  }
})(__PAGE__);
