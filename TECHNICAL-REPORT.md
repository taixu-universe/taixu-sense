# Taixu Sense: A 50 Hz Raw Screen and Audio Sensor Layer for Desktop Agents

> 技术报告草稿 / arXiv preprint draft ｜ v44.7 ｜ 2026-12-01
> **This is a research prototype, not a product. All claims below are scoped to the frozen v44.7 build and the recorded evidence; unverified items are marked UNVERIFIED.**

## Abstract

Desktop agents need a continuous, temporally aligned, physically grounded view of the screen and system audio, but most perception stacks return semantic conclusions (OCR, captions, object labels) rather than raw measurements. We present **Taixu Sense**, a Windows-only sensor layer that captures screen content via DXGI Desktop Duplication and system audio via WASAPI loopback at 50 Hz, exposing 178 physical columns (luminance, color, gradients, motion/optical flow, loudness, spectral bands, events, window geometry, etc.) plus raw detail pixels through shared memory. The layer deliberately provides **no semantics, no labels, no predictions, and no actuators**; NaN means "not measured," not zero. We describe the data contract, the bounded 10 s ring, the active fovea/request interface, and the engineering trade-offs (NVIDIA NVOF fallback, HDR limitations, single-display assumptions). We report the frozen acceptance evidence and, separately, a same-scene E2 comparison between v44.7 and an independent raw capture: 71 columns covered, 60 consistent, 0 inconsistent, 6 value-level consistent with audio block-alignment uncertainty, and 5 with insufficient evidence. We release the implementation as a reference for computer-use agents and active-perception research.

## 1. Motivation

- Computer-use/desktop agents typically consume screenshots + OCR/accessibility trees; this loses timing, motion, audio, and uncertainty.
- Active perception needs the agent to decide *where/when/how fast* to sample, under a budget.
- A sensor layer should be a **contract for physical questions**, not a semantic oracle.

## 2. Design

- 50 Hz slot ring, 500 slots (10 s), fixed 178-column ABI.
- Two capture paths: DDA (screen, SDR BGRA8; HDR path UNVERIFIED), WASAPI loopback (48 kHz, 20 ms blocks, 10 ms hop).
- GPU preprocessing: 320×200 luma/linear-RGB color line; NVOF-640 optical flow (fallback 320/legacy block matching).
- Side segments: Patch3 (8 fovea 1:1 + 20 tiles 1:2), Flow2, Chg2, Win2, Evt2, Spec2, Space2, Track2, AV2.
- Control/request: Ctl/Ctl2/Fov/Req; request → ack, no silent merge.
- Shared memory `Taixu.Sense.*`; default no disk/network; NaN = not measured.
- Explicit non-goals: no semantics, no prediction, no actuator, no GUI/video encoding.

## 3. Evidence (frozen v44.7)

- L1 4/4 + ABI; L2 20/20; L3 48 groups + V36-22 columns; coverage probe 24/0.
- Known UNVERIFIED: HDR true path, real device loss, 640-vs-320 strict 50 Hz gain, Track2 decision layer, long-run/multi-monitor.
- E2 same-scene (v44.7 vs independent GDI+PCM raw capture): 71 columns covered, 60 consistent, 0 inconsistent, 6 value-level/audio-alignment uncertain, 5 insufficient; Flow2 segment→column aggregation 9 columns max |Δ| ≤ 5.7e-14; write QPC vs slot T 0 µs.
- Full 178-column parity is **not yet proven**; 52 rows of the capability matrix still require raw-data reruns.

## 4. Limitations (honest)

- Windows/NVIDIA/2560×1600@180 assumptions; single display; no camera/microphone.
- 50.31 MiB/s readback is a metering estimate, not end-to-end CPU/latency.
- Some columns are hardware/driver-dependent; HDR and real device-removal are unverified.
- No public SDK/ABI stability guarantee yet; 178-column schema is documented in-repo but not externally standardized.
- Privacy: captures full screen + system audio; default no disk/network, but user consent is required.

## 5. Related work (to expand)

- Screen capture/recording: OBS, DXGI Desktop Duplication docs;
- Optical flow: NVIDIA NVOF, OpenCV DIS/LK;
- Audio: WASAPI loopback, ITU-R BS.1770 loudness, ERB/mel filterbanks;
- Agent perception: computer-use agents, accessibility trees, GUI grounding;
- Active perception/active inference: top-down sampling under budget.
> This draft is not a systematic related-work review; add citations before arXiv submission.

## 6. Reproducibility

- Code: `src/`, build: `build.ps1`; demo: `demo/capture_last5.ps1`;
- Frozen hashes: `HASHES.md`; limitations: `README.md` / `docs/`;
- Same-scene E2 scripts/data are in the private v2 research tree; a privacy-safe controlled-stimulus subset can be released later.

## 7. Citation

```bibtex
@misc{taixu_sense_2026,
  title  = {Taixu Sense: A 50 Hz Raw Screen and Audio Sensor Layer for Desktop Agents},
  author = {{Taixu Universe}},
  year   = {2026},
  note   = {v44.7, research prototype},
  url    = {https://github.com/taixu-universe/taixu-sense}
}
```
