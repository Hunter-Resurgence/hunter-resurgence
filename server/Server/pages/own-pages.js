// The first script of `/client` when a route has a page of this server's own (ClientPages.cs). The server never sees the part of the address after `#`, so the page is picked here:
// on such a route the original page's scripts are left out and the own one is added. `pages`: route -> script address.
(function (pages) {
  "use strict";
  var route = location.hash.slice(1).split("/")[0];
  if (!Object.prototype.hasOwnProperty.call(pages, route)) return;
  window.hrOwnPage = true;
  // Registered before the loader's listener (FirstLoad), so the original's scripts are gone when it adds what it deferred. The load waits for a script added here.
  document.addEventListener("DOMContentLoaded", function () {
    [].forEach.call(document.querySelectorAll("script[data-hr-src]"), function (s) { s.parentNode.removeChild(s); });
    var script = document.createElement("script");
    script.src = pages[route];
    document.body.appendChild(script);
  });
})(__PAGES__);
