(function () {
  "use strict";

  if (window.__geiserxOutboundTelemetry) return;
  window.__geiserxOutboundTelemetry = true;

  var REPO = "whisper-subs";
  var REF_PARAMS = {
    ref_id: true,
    referralcode: true,
    via: true,
  };

  function hasRefParam(searchParams) {
    var matched = false;
    searchParams.forEach(function (_value, key) {
      if (Object.prototype.hasOwnProperty.call(REF_PARAMS, key.toLowerCase())) {
        matched = true;
      }
    });
    return matched;
  }

  function hasPathPrefix(path, prefix) {
    return path === prefix || path.indexOf(prefix + "/") === 0;
  }

  // `outbound-ref` intentionally tracks both referral and direct support clicks
  // (distinguished by the `provider` property) for unified docs telemetry.
  function detectProvider(anchor) {
    var explicit = anchor.getAttribute("data-ref-provider");
    if (explicit) return explicit;

    var href = anchor.getAttribute("href") || "";
    if (!href) return null;

    var url;
    try {
      url = new URL(href, window.location.href);
    } catch (_e) {
      return null;
    }

    if (url.protocol !== "http:" && url.protocol !== "https:") return null;

    var host = url.hostname.toLowerCase().replace(/^www\./, "");
    var path = url.pathname.toLowerCase();

    if (host === "cloud.vast.ai" || host.endsWith(".vast.ai") || host === "vast.ai") return "vast-ai";
    if (host === "partner.pcloud.com" || host.endsWith(".pcloud.com") || host === "pcloud.com") return "pcloud";
    if (host === "unraid.net" || host.endsWith(".unraid.net")) return "unraid";
    if (host === "hostinger.com" || host.endsWith(".hostinger.com")) return "hostinger";
    if (host === "webdock.io" || host.endsWith(".webdock.io")) return "webdock";
    if (host === "railway.com" || host === "railway.app") return "railway";
    if (host === "github.com" && path.indexOf("/sponsors/") === 0) return "github-sponsors";
    if (host === "buymeacoffee.com") return "buy-me-a-coffee";
    if (host === "geiserx.github.io" && hasPathPrefix(path, "/referrals")) return "referrals-hub";

    if (hasRefParam(url.searchParams)) {
      return host;
    }

    return null;
  }

  function handleInteraction(event) {
    if (event.type === "auxclick" && event.button !== 1) return;
    var target = event.target;
    if (!target || typeof target.closest !== "function") return;
    var anchor = target.closest("a[href]");
    if (!anchor) return;

    var provider = detectProvider(anchor);
    if (!provider) return;

    if (window.umami && typeof window.umami.track === "function") {
      window.umami.track("outbound-ref", {
        provider: provider,
        repo: REPO,
        path: window.location.pathname,
      });
    }
  }

  document.addEventListener("click", handleInteraction, { capture: true, passive: true });
  document.addEventListener("auxclick", handleInteraction, { capture: true, passive: true });
})();
