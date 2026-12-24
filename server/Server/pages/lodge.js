// This server's pages for the two lodge routes (ClientPages.cs; docs/server/current-build.md#previous-page): the lodge selection at a lodge's door (`lodge_select`) and the lodge
// editor (`lodge_edit`), which the install's previous page has not. They use the game's `hunter` object, whose answers are promises, and this server.
(function () {
  "use strict";
  var game = window.hunter, words = {};
  var route = location.hash.slice(1).split("/")[0];
  var main = document.getElementById("main") || document.body;

  function text(key, english) { return words[key] || english; }

  function el(tag, className, label) {
    var element = document.createElement(tag);
    if (className) element.className = className;
    if (label !== undefined) element.textContent = label;
    return element;
  }

  function button(label, run, className) {
    var b = el("button", className ? "hr-button " + className : "hr-button", label);
    b.type = "button";
    b.addEventListener("click", run);
    return b;
  }

  function resume() { game.resumeGame(); }
  function leave() { Promise.resolve(game.cancelLodge()).then(resume, resume); }
  window.ewcallback = { closeRequest: resume, onPlayerDeath: resume, onBrowserClose: function () { } };

  var style = el("style", "", ".tab-bar{display:none}html,body{background:#111}"
    + ".hr-page{box-sizing:border-box;max-width:762px;height:100vh;margin:0 auto;overflow:auto;padding:15px;color:#999;background:#262626;font:14px Roboto,Arial,sans-serif}"
    + ".hr-head{display:flex;justify-content:space-between;align-items:center;gap:15px;margin-bottom:15px;padding-bottom:15px;border-bottom:1px solid #303030}"
    + ".hr-head h2{margin:0;font-size:20px;line-height:30px;color:#fff}"
    + ".hr-button{padding:5px 12px;border:1px solid #666;border-radius:3px;background:#303030;color:#ccc;font:inherit;cursor:pointer}"
    + ".hr-button:hover,.hr-button:focus-visible{background:#3b3b3b;color:#fff}"
    + ".hr-button.hr-on{border-color:#f9560d;background:#f9560d;color:#fff}"
    + ".hr-tabs .hr-button{margin:0 8px 8px 0}"
    + ".hr-card{box-sizing:border-box;display:inline-block;vertical-align:top;width:230px;margin:0 10px 15px 0;padding:15px;border-radius:3px;background:#202020;text-align:center}"
    + ".hr-card img{display:block;width:200px;height:200px;margin:0 auto 10px;border-radius:3px;object-fit:cover}"
    + ".hr-card .hr-button{display:block;width:100%;margin-top:5px;overflow:hidden;white-space:nowrap;text-overflow:ellipsis}"
    + ".hr-frame{position:fixed;top:0;left:0;width:100%;height:100%;border:0;background:#111}");
  document.head.appendChild(style);

  window.hunterSetLocale = function (s) { words = s; };
  function script(code) {
    return new Promise(function (ok, failed) {
      var element = el("script");
      element.src = "/static/app/previous/locale/" + encodeURIComponent(code) + ".js";
      element.onload = ok;
      element.onerror = failed;
      document.body.appendChild(element);
    });
  }
  // the page is drawn first, with English words, and again when the language's are there
  var worded = Promise.resolve().then(function () { return game.getLocale(); })
    .then(function (code) { return script(String(code || "en_us").toLowerCase()); })
    .catch(function () { return script("en_us"); })
    .catch(function (e) { console.warn(e); });

  function failure(into, error) {
    console.warn(error);
    into.textContent = text("hun_web_gui_error", "Something went wrong.");
  }

  function selection() {
    var page = el("div", "hr-page"), head = el("div", "hr-head"), title = el("h2"), back = button("", leave);
    var bar = el("div", "hr-tabs"), people = el("div", "hr-tabs"), list = el("div");
    head.append(title, back);
    page.append(head, bar, people, list);
    main.replaceChildren(page);
    function label() {
      title.textContent = text("hun_webgui_trophy_lodge_selector_title", "Trophy Lodge Selection");
      back.textContent = text("cli_resume_game", "Resume game");
    }
    label();
    var wanted = 0; // the latest list asked for: an earlier one's late answer is dropped

    // A token lives for minutes and the game renews it: it is asked for at each request. `init`: the request, or a function of the token that makes it.
    function api(path, init) {
      return Promise.resolve().then(function () { return game.getAccessToken(); }).then(function (token) {
        if (!token) throw new Error(path + ": the game gave no token");
        var request = Object.assign({}, typeof init === "function" ? init(token) : init);
        request.headers = Object.assign({ Authorization: "Bearer " + token }, request.headers);
        return fetch(path, request);
      }).then(function (reply) {
        if (!reply.ok) throw new Error(path + " " + reply.status);
        return reply.text();
      }).then(function (body) { return body ? JSON.parse(body) : null; });
    }

    function lodgesOf(path) {
      return api(path).then(function (lodges) {
        if (!Array.isArray(lodges)) throw new Error(path + " is no list");
        return Promise.all(lodges.map(function (lodge) {
          return api("/v1/gameengine/trophylodge/lodge/" + lodge.lodge_engine_id).then(function (type) {
            lodge.picture = "/content/lodge/lodges/" + type.image_url;
            return lodge;
          }, function () { return lodge; });
        }));
      });
    }

    function card(lodge, owner) {
      var box = el("div", "hr-card");
      if (lodge.picture) {
        var picture = el("img");
        picture.alt = "";
        picture.addEventListener("error", function () { picture.remove(); }); // a lodge without a picture here: its card without one
        picture.src = lodge.picture;
        box.appendChild(picture);
      }
      box.appendChild(button(lodge.name, function () {
        Promise.resolve(owner === undefined ? game.getLocalPlayerGuid() : owner).then(function (id) { game.loadLodge(id, lodge.id); });
      }, "hr-on"));
      return box;
    }

    function save(lodge) {
      api("/v1/game/user/lodges/" + lodge.id + "/settings", {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ name: lodge.name, locked: !!lodge.locked, style_id: lodge.style_id })
      }).then(own, function (e) { failure(list, e); });
    }

    function own() {
      var mine = ++wanted;
      lodgesOf("/v1/game/user/lodges").then(function (lodges) {
        if (mine !== wanted) return;
        if (!lodges.length) {
          list.textContent = text("hun_webgui_trophy_lodge_selector_no_lodges", "You currently don't own any lodges.");
          return;
        }
        list.replaceChildren.apply(list, lodges.map(function (lodge) {
          var box = card(lodge);
          box.appendChild(button(lodge.locked ? text("hun_web_gui_show", "Show") : text("hun_web_gui_hide", "Hide"), function () {
            lodge.locked = !lodge.locked;
            save(lodge);
          }));
          box.appendChild(button(text("hun_web_gui_rename", "Rename Lodge"), function () {
            var name = window.prompt(text("hun_web_gui_rename", "Rename Lodge"), lodge.name);
            if (name) {
              lodge.name = name;
              save(lodge);
            }
          }));
          return box;
        }));
      }).catch(function (e) { if (mine === wanted) failure(list, e); });
    }

    function ofPerson(person) {
      var mine = ++wanted;
      list.textContent = "";
      lodgesOf("/v1/game/user/" + person.id + "/lodges").then(function (lodges) {
        if (mine !== wanted) return;
        lodges = lodges.filter(function (lodge) { return !lodge.locked; });
        if (!lodges.length) {
          list.textContent = text("hun_webgui_trophy_lodge_selector_no_lodges_other", "{name} doesn't own any lodges yet.").replace("{name}", function () { return person.name; });
          return;
        }
        list.replaceChildren.apply(list, lodges.map(function (lodge) { return card(lodge, person.id); }));
      }).catch(function (e) { if (mine === wanted) failure(list, e); });
    }

    function mark(row, chosen) {
      [].forEach.call(row.children, function (b) { b.classList.toggle("hr-on", b === chosen); });
    }

    // The other players of the game and the friends, for the host (and a player alone), and for a joining player whose launcher said his game loads another's lodge.
    function others() {
      return Promise.resolve(game.isHost()).then(function (host) {
        return host || api("/v1/game/user/lodge_join").then(function (a) { return !!a && a.lodge_join === true; }, function () { return false; });
      }).then(function (allowed) {
        if (!allowed) return;
        return Promise.all([
          game.getLocalPlayerGuid(),
          game.getPlayerList(),
          api("/v1/Me/friends", function (token) { return { method: "POST", body: new URLSearchParams({ oauth_access_token: token }) }; }).catch(function () { return null; })
        ]).then(function (answers) {
          var me = String(answers[0]), players = typeof answers[1] === "string" ? JSON.parse(answers[1]) : answers[1];
          var groups = [
            [text("hr_players_lodges", "Players Lodges"), (players || []).filter(function (p) { return p.user_id && String(p.user_id) !== me; }).map(function (p) { return { id: p.user_id, name: p.name }; })],
            [text("hun_webgui_trophy_lodge_friends_lodges", "Friends Lodges"), ((answers[2] || {}).friends || []).map(function (f) { return { id: f.id, name: f.handle }; })]
          ].filter(function (group) { return group[1].length; });
          if (!groups.length) return;
          var mineTab = button(text("hun_webgui_trophy_lodge_my_lodges", "My Lodges"), function () {
            mark(bar, mineTab);
            people.replaceChildren();
            own();
          }, "hr-on");
          bar.appendChild(mineTab);
          groups.forEach(function (group) {
            var tab = button(group[0], function () {
              wanted++;
              mark(bar, tab);
              list.textContent = "";
              people.replaceChildren.apply(people, group[1].map(function (person) {
                var b = button(person.name, function () {
                  mark(people, b);
                  ofPerson(person);
                });
                return b;
              }));
            });
            bar.appendChild(tab);
          });
        });
      });
    }

    worded.then(function () {
      label();
      own();
      return others();
    }).catch(function (e) { failure(list, e); });
  }

  // The lodge editor of the install (the server answers this address from its archives), opened as the current page opens it.
  function editor() {
    var frame = el("iframe", "hr-frame");
    function failed(error) {
      var page = el("div", "hr-page"), words_ = el("p");
      main.replaceChildren(page);
      page.append(words_, button(text("cli_resume_game", "Resume game"), leave));
      failure(words_, error);
    }
    frame.addEventListener("load", function () {
      try {
        if (typeof frame.contentWindow.setURL !== "function") throw new Error("the lodge editor did not start");
        frame.contentWindow.setURL("/game-management/lodge-edit");
      } catch (e) {
        worded.then(function () { failed(e); });
      }
    });
    function name() { frame.title = text("hun_webgui_trophy_lodge_editor_title", "Trophy Lodge Editor"); }
    name();
    worded.then(name);
    frame.src = "/static/app/previous/webgui/index.html";
    main.replaceChildren(frame);
  }

  (route === "lodge_edit" ? editor : selection)();
})();
