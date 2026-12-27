(function () {
  "use strict";

  var MODELS = {
    "large-v3-turbo": {
      label: "large-v3-turbo (recommended)",
      cpuSpeed: 0.7,
      gpuSpeed3060: 14,
      gpuSpeed4090: 38,
      workerModel: "large-v3-turbo-q5_0",
      dialect: "openai",
    },
    "large-v3": {
      label: "large-v3 (highest accuracy)",
      cpuSpeed: 0.35,
      gpuSpeed3060: 7,
      gpuSpeed4090: 22,
      workerModel: "large-v3-q5_0",
      dialect: "openai",
    },
    medium: {
      label: "medium (balanced)",
      cpuSpeed: 1.2,
      gpuSpeed3060: 20,
      gpuSpeed4090: 50,
      workerModel: "medium-q5_0",
      dialect: "openai",
    },
    "Qwen3-ASR": {
      label: "Qwen3-ASR (30-language neural ASR)",
      cpuSpeed: 0.5,
      gpuSpeed3060: 12,
      gpuSpeed4090: 32,
      workerModel: "qwen3-asr-1.7b-q8_0.gguf",
      dialect: "crispasr",
    },
  };

  var GPU_PRESETS = [
    { id: "rtx3060", label: "RTX 3060 12 GB", rate: 0.15, tier: 0.0 },
    { id: "rtx3090", label: "RTX 3090 24 GB", rate: 0.28, tier: 0.55 },
    { id: "rtx4090", label: "RTX 4090 24 GB", rate: 0.45, tier: 1.0 },
    { id: "rtx4090-peak", label: "RTX 4090 (peak)", rate: 0.6, tier: 1.0 },
  ];

  var VAST_URL = "https://cloud.vast.ai/?ref_id=452772";

  function formatDuration(hours) {
    if (!Number.isFinite(hours) || hours <= 0) return "0m";
    var totalMinutes = Math.round(hours * 60);
    if (totalMinutes < 60) return totalMinutes + "m";
    var totalHours = Math.floor(totalMinutes / 60);
    var mins = totalMinutes % 60;
    if (totalHours < 24) {
      return mins > 0 ? totalHours + "h " + mins + "m" : totalHours + "h";
    }
    var days = Math.floor(totalHours / 24);
    var remHours = totalHours % 24;
    return remHours > 0 ? days + "d " + remHours + "h" : days + "d";
  }

  function formatUsd(amount) {
    if (!Number.isFinite(amount) || amount < 0) return "$0.00";
    return "$" + amount.toFixed(2);
  }

  function estimateGpuSpeed(model, tier) {
    var clamped = Math.max(0, Math.min(1, tier));
    return model.gpuSpeed3060 + clamped * (model.gpuSpeed4090 - model.gpuSpeed3060);
  }

  function buildCommand(modelKey) {
    var m = MODELS[modelKey] || MODELS["large-v3-turbo"];
    if (m.dialect === "crispasr") {
      return (
        "crispasr --server --host 0.0.0.0 --port 9020 --backend qwen3 \\\n" +
        "  -m " + m.workerModel + " -vm ggml-silero-v6.2.0.bin \\\n" +
        "  -am canary-ctc-aligner-q4_k.gguf --force-aligner -sp -ml 42 -sow \\\n" +
        "  --lid-backend off --cache-dir /models --api-keys \"REPLACE_WITH_SECRET\""
      );
    }
    return (
      "docker run -d --name whisper-subs-worker --gpus all -p 9010:8080 \\\n" +
      "  -e NVIDIA_DRIVER_CAPABILITIES=compute,utility,graphics \\\n" +
      "  -e WHISPER_MODEL=" + m.workerModel + " \\\n" +
      "  -e API_KEY=\"REPLACE_WITH_SECRET\" \\\n" +
      "  -v whisper-models:/models \\\n" +
      "  drumsergio/whisper-subs-worker:0.1.6"
    );
  }

  function mountCalculator(root) {
    if (!root || root.dataset.wsCalcInit === "1") return;
    root.dataset.wsCalcInit = "1";

    var state = {
      hours: 200,
      model: "large-v3-turbo",
      gpuId: "rtx4090",
      tier: 1.0,
      rate: 0.45,
    };

    root.innerHTML = [
      '<div class="ws-calc">',
      '  <div class="ws-calc__grid">',
      '    <div class="ws-calc__field">',
      '      <label class="ws-calc__label" for="ws-calc-hours-num">Library video hours</label>',
      '      <div class="ws-calc__slider-row">',
      '        <input id="ws-calc-hours-range" class="ws-calc__range" type="range" min="10" max="2000" step="10" value="200" aria-label="Library video hours slider">',
      '        <input id="ws-calc-hours-num" class="ws-calc__number" type="number" min="1" max="20000" step="10" value="200">',
      '        <span class="ws-calc__unit">hrs</span>',
      "      </div>",
      "    </div>",
      '    <div class="ws-calc__field">',
      '      <label class="ws-calc__label" for="ws-calc-model">Transcription model</label>',
      '      <select id="ws-calc-model" class="ws-calc__select">',
      '        <option value="large-v3-turbo" selected>large-v3-turbo (recommended)</option>',
      '        <option value="large-v3">large-v3 (highest accuracy)</option>',
      '        <option value="medium">medium (balanced)</option>',
      '        <option value="Qwen3-ASR">Qwen3-ASR (30-language neural ASR)</option>',
      "      </select>",
      "    </div>",
      '    <div class="ws-calc__field ws-calc__field--full">',
      '      <label class="ws-calc__label" for="ws-calc-rate-num">Hourly GPU rate (USD/hr on Vast.ai)</label>',
      '      <div class="ws-calc__presets" role="group" aria-label="GPU rate presets">',
      GPU_PRESETS.map(function (p) {
        var active = p.id === state.gpuId ? " ws-calc__preset--active" : "";
        return (
          '<button type="button" class="ws-calc__preset' + active + '" data-gpu-id="' + p.id + '" data-tier="' + p.tier + '" data-rate="' + p.rate.toFixed(2) + '">' +
          p.label + " &middot; $" + p.rate.toFixed(2) + "/hr" +
          "</button>"
        );
      }).join(""),
      "      </div>",
      '      <div class="ws-calc__slider-row">',
      '        <input id="ws-calc-rate-range" class="ws-calc__range" type="range" min="0.15" max="0.60" step="0.01" value="0.45" aria-label="Hourly GPU rate slider">',
      '        <input id="ws-calc-rate-num" class="ws-calc__number" type="number" min="0.05" max="5.00" step="0.01" value="0.45">',
      '        <span class="ws-calc__unit">$/hr</span>',
      "      </div>",
      "    </div>",
      "  </div>",
      '  <div class="ws-calc__results" aria-live="polite">',
      '    <div class="ws-calc__stat">',
      '      <span class="ws-calc__stat-label">Local CPU (4-core NAS)</span>',
      '      <strong id="ws-calc-cpu-time" class="ws-calc__stat-value">—</strong>',
      '      <span id="ws-calc-cpu-rate" class="ws-calc__stat-sub">—</span>',
      "    </div>",
      '    <div class="ws-calc__stat ws-calc__stat--accent">',
      '      <span class="ws-calc__stat-label">Rented GPU time</span>',
      '      <strong id="ws-calc-gpu-time" class="ws-calc__stat-value">—</strong>',
      '      <span id="ws-calc-speedup" class="ws-calc__stat-sub">—</span>',
      "    </div>",
      '    <div class="ws-calc__stat ws-calc__stat--highlight">',
      '      <span class="ws-calc__stat-label">Estimated total on <a href="' + VAST_URL + '" target="_blank" rel="noopener noreferrer" data-ref-provider="vast-ai">Vast.ai</a></span>',
      '      <strong id="ws-calc-total-cost" class="ws-calc__stat-value">—</strong>',
      '      <span id="ws-calc-cost-sub" class="ws-calc__stat-sub">Includes ~10% spin-up &amp; model download buffer</span>',
      "    </div>",
      "  </div>",
      '  <div class="ws-calc__cmd-wrap">',
      '    <div class="ws-calc__cmd-header">',
      '      <span class="ws-calc__cmd-title">Remote worker startup command</span>',
      '      <button type="button" id="ws-calc-copy" class="ws-calc__copy-btn">Copy command</button>',
      "    </div>",
      '    <pre class="ws-calc__pre"><code id="ws-calc-cmd"></code></pre>',
      "  </div>",
      '  <div class="ws-calc__cta-row">',
      '    <a class="md-button" href="' + VAST_URL + '" target="_blank" rel="noopener noreferrer" data-ref-provider="vast-ai">Browse hourly GPUs on Vast.ai</a>',
      "  </div>",
      "</div>",
    ].join("\n");

    var hoursRange = root.querySelector("#ws-calc-hours-range");
    var hoursNum = root.querySelector("#ws-calc-hours-num");
    var modelSel = root.querySelector("#ws-calc-model");
    var rateRange = root.querySelector("#ws-calc-rate-range");
    var rateNum = root.querySelector("#ws-calc-rate-num");
    var presetBtns = root.querySelectorAll(".ws-calc__preset");
    var cpuTimeEl = root.querySelector("#ws-calc-cpu-time");
    var cpuRateEl = root.querySelector("#ws-calc-cpu-rate");
    var gpuTimeEl = root.querySelector("#ws-calc-gpu-time");
    var speedupEl = root.querySelector("#ws-calc-speedup");
    var totalCostEl = root.querySelector("#ws-calc-total-cost");
    var cmdEl = root.querySelector("#ws-calc-cmd");
    var copyBtn = root.querySelector("#ws-calc-copy");

    function updatePresets() {
      presetBtns.forEach(function (btn) {
        if (btn.getAttribute("data-gpu-id") === state.gpuId) {
          btn.classList.add("ws-calc__preset--active");
        } else {
          btn.classList.remove("ws-calc__preset--active");
        }
      });
    }

    function render() {
      var m = MODELS[state.model] || MODELS["large-v3-turbo"];
      var cpuHours = state.hours / m.cpuSpeed;
      var gpuSpeed = estimateGpuSpeed(m, state.tier);
      var gpuHours = state.hours / gpuSpeed;
      var billedHours = gpuHours * 1.1;
      var totalCost = billedHours * state.rate;
      var speedup = Math.round(gpuSpeed / m.cpuSpeed);

      cpuTimeEl.textContent = formatDuration(cpuHours);
      cpuRateEl.textContent = "~" + m.cpuSpeed.toFixed(2) + "× realtime";
      gpuTimeEl.textContent = formatDuration(gpuHours);
      speedupEl.textContent = "~" + Math.round(gpuSpeed) + "× realtime (" + speedup + "× faster)";
      totalCostEl.textContent = formatUsd(totalCost);
      cmdEl.textContent = buildCommand(state.model);
      updatePresets();
    }

    hoursRange.addEventListener("input", function () {
      state.hours = Math.max(1, parseFloat(hoursRange.value) || 1);
      hoursNum.value = String(state.hours);
      render();
    });

    hoursNum.addEventListener("input", function () {
      var v = parseFloat(hoursNum.value);
      if (Number.isFinite(v) && v > 0) {
        if (v > 20000) {
          v = 20000;
          hoursNum.value = String(v);
        }
        state.hours = v;
        hoursRange.value = String(Math.min(2000, Math.max(10, state.hours)));
        render();
      }
    });

    hoursNum.addEventListener("change", function () {
      var v = parseFloat(hoursNum.value);
      if (!Number.isFinite(v) || v < 1) {
        state.hours = Math.max(1, state.hours);
      } else {
        state.hours = Math.min(20000, v);
      }
      hoursNum.value = String(state.hours);
      hoursRange.value = String(Math.min(2000, Math.max(10, state.hours)));
      render();
    });

    modelSel.addEventListener("change", function () {
      state.model = modelSel.value;
      render();
    });

    rateRange.addEventListener("input", function () {
      state.rate = Math.max(0.05, parseFloat(rateRange.value) || 0.15);
      rateNum.value = state.rate.toFixed(2);
      render();
    });

    rateNum.addEventListener("input", function () {
      var v = parseFloat(rateNum.value);
      if (Number.isFinite(v) && v > 0) {
        if (v > 5.0) {
          v = 5.0;
          rateNum.value = v.toFixed(2);
        }
        state.rate = v;
        rateRange.value = String(Math.min(0.6, Math.max(0.15, state.rate)));
        render();
      }
    });

    rateNum.addEventListener("change", function () {
      var v = parseFloat(rateNum.value);
      if (!Number.isFinite(v) || v < 0.05) {
        state.rate = Math.max(0.05, state.rate);
      } else {
        state.rate = Math.min(5.0, v);
      }
      state.rate = Number(state.rate.toFixed(2));
      rateNum.value = state.rate.toFixed(2);
      rateRange.value = String(Math.min(0.6, Math.max(0.15, state.rate)));
      render();
    });

    presetBtns.forEach(function (btn) {
      btn.addEventListener("click", function () {
        var r = parseFloat(btn.getAttribute("data-rate"));
        var t = parseFloat(btn.getAttribute("data-tier"));
        var gpuId = btn.getAttribute("data-gpu-id");
        if (Number.isFinite(r) && Number.isFinite(t) && gpuId) {
          state.gpuId = gpuId;
          state.tier = t;
          state.rate = r;
          rateRange.value = r.toFixed(2);
          rateNum.value = r.toFixed(2);
          render();
        }
      });
    });

    copyBtn.addEventListener("click", function () {
      var text = cmdEl.textContent || "";
      function showStatus(label, ms) {
        copyBtn.textContent = label;
        window.setTimeout(function () {
          copyBtn.textContent = "Copy command";
        }, ms);
      }
      function fallbackSelect() {
        var selected = false;
        try {
          var range = document.createRange();
          range.selectNodeContents(cmdEl);
          var selection = window.getSelection();
          if (selection) {
            selection.removeAllRanges();
            selection.addRange(range);
            selected = true;
          }
        } catch (_err) {
          // Selection API unavailable; command remains manually selectable in <pre>.
        }
        showStatus(
          selected ? "Copy failed — text selected" : "Copy failed — select the command manually",
          2500
        );
      }
      if (navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(text).then(function () {
          showStatus("Copied", 1800);
        }, fallbackSelect);
      } else {
        fallbackSelect();
      }
    });

    render();
  }

  function initAll() {
    var nodes = document.querySelectorAll("[data-ws-gpu-calculator]");
    nodes.forEach(mountCalculator);
  }

  if (typeof document$ !== "undefined" && document$.subscribe) {
    document$.subscribe(initAll);
  } else if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", initAll);
  } else {
    initAll();
  }

  if (typeof MutationObserver !== "undefined" && document.documentElement) {
    var observer = new MutationObserver(function () {
      var unmounted = document.querySelector("[data-ws-gpu-calculator]:not([data-ws-calc-init='1'])");
      if (unmounted) initAll();
    });
    observer.observe(document.documentElement, { childList: true, subtree: true });
  }
})();
