(() => {
  const tagName = "magpie-playable-poster";
  if (customElements.get(tagName)) return;

  const template = document.createElement("template");
  template.innerHTML = `
    <style>
      :host {
        position: absolute;
        inset: 0;
        z-index: 2;
        overflow: hidden;
        pointer-events: none;
        background: var(--bg-secondary, #f9fafb);
      }
      :host([data-playing]) { container-type: size; }
      :host([data-playing]:not([data-magpie-selection-mode="true"])) { z-index: 4; }
      .stage { --clip-ratio: calc(16 / 9); }
      img, video, iframe {
        position: absolute;
        inset: 0;
        width: 100%;
        height: 100%;
        border: 0;
        object-fit: contain;
      }
      .backdrop {
        object-fit: cover;
        filter: blur(12px);
        transform: scale(1.2);
      }
      button {
        position: absolute;
        top: 50%;
        left: 50%;
        transform: translate(-50%, -50%);
        width: clamp(44px, 32%, 64px);
        aspect-ratio: 1;
        border: 0;
        border-radius: 50%;
        display: grid;
        place-items: center;
        padding: 0;
        background: transparent;
        cursor: pointer;
        pointer-events: auto;
      }
      :host([data-playing]) button {
        width: 100%;
        height: 100%;
        border-radius: 0;
      }
      video, iframe, :host([data-playing][data-magpie-selection-mode="true"]) button {
        inset: 0;
        transform: none;
        margin: auto;
        width: min(100%, 100cqh * var(--clip-ratio));
        height: min(100%, 100cqw / var(--clip-ratio));
      }
      button:focus-visible {
        outline: var(--focus-ring-width, 2px) solid var(--focus-ring-color, #2563eb);
        outline-offset: -2px;
      }
      button::before {
        content: "";
        width: 100%;
        aspect-ratio: 1;
        border-radius: 50%;
        background: rgb(0 0 0 / 65%);
      }
      button::after {
        content: "";
        position: absolute;
        width: 40%;
        aspect-ratio: 1;
        background: white;
        clip-path: polygon(15% 0, 95% 50%, 15% 100%);
      }
      :host([data-playing]) button::before { width: clamp(44px, 32%, 64px); }
      :host([data-playing]) button::after {
        width: clamp(18px, 13%, 26px);
        clip-path: inset(8% round 2px);
      }
      :host([data-playing]) button:not(:hover)::before,
      :host([data-playing]) button:not(:hover)::after { visibility: hidden; }
    </style>
    <div class="stage"></div>
  `;

  function readClip(data) {
    if (data.magpieDeclaresPreviews !== "true") return null;

    const value = data.magpiePreviewUrl;
    if (!URL.canParse(value)) return null;
    const url = new URL(value);
    if (!["http:", "https:"].includes(url.protocol)) return null;

    const label = data.magpiePreviewTitle?.trim() || "preview";
    const host = url.hostname.replace(/^www\./, "");
    if (["youtu.be", "youtube.com", "youtube-nocookie.com", "m.youtube.com"].includes(host)) {
      const id = host === "youtu.be"
        ? url.pathname.split("/")[1]
        : url.searchParams.get("v") || url.pathname.match(/^\/embed\/([^/]+)/)?.[1];
      if (!id || !/^[\w-]+$/.test(id)) return null;
      return { label, youtubeId: id };
    }

    // Only the YouTube player supports the embed controls used here.
    if (data.magpiePreviewEmbedKind?.trim()) return null;
    return { label, url: url.href };
  }

  function createFrame(clip) {
    const frame = document.createElement("iframe");
    frame.title = clip.label;
    frame.allow = "autoplay; encrypted-media";
    frame.referrerPolicy = "strict-origin-when-cross-origin";
    frame.setAttribute("sandbox", "allow-scripts allow-same-origin allow-presentation");
    frame.src = `https://www.youtube-nocookie.com/embed/${clip.youtubeId}?autoplay=1&mute=1&controls=0&disablekb=1&fs=0&playsinline=1&rel=0`;
    return frame;
  }

  function createVideo(clip) {
    const video = document.createElement("video");
    video.muted = true;
    video.volume = 0;
    video.playsInline = true;
    video.disablePictureInPicture = true;
    video.disableRemotePlayback = true;
    video.addEventListener("volumechange", () => {
      if (!video.muted) video.muted = true;
      if (video.volume !== 0) video.volume = 0;
    });
    video.src = clip.url;
    return video;
  }

  class PlayablePoster extends HTMLElement {
    static observedAttributes = [
      "data-magpie-declares-previews",
      "data-magpie-poster-url",
      "data-magpie-preview-url",
      "data-magpie-preview-title",
      "data-magpie-preview-embed-kind",
    ];

    #stage;
    #media;
    #label;

    constructor() {
      super();
      const root = this.attachShadow({ mode: "open" });
      root.append(template.content.cloneNode(true));
      this.#stage = root.querySelector(".stage");
    }

    connectedCallback() {
      this.#render();
    }

    disconnectedCallback() {
      this.#stop();
    }

    attributeChangedCallback(name, previous, current) {
      if (this.isConnected && previous !== current) this.#render();
    }

    #render() {
      this.#stop();
      this.#stage.replaceChildren();
      const posterUrl = this.dataset.magpiePosterUrl;
      if (posterUrl) this.#showPoster(posterUrl);

      const clip = readClip(this.dataset);
      if (!clip) return;

      const button = document.createElement("button");
      button.type = "button";
      this.#label = clip.label;
      button.ariaLabel = "Play " + clip.label;
      button.addEventListener("click", (event) => {
        event.preventDefault();
        event.stopPropagation();
        if (this.#media) this.#stop();
        else this.#play(clip, button);
      });
      this.#stage.append(button);
    }

    #showPoster(url) {
      const poster = document.createElement("img");
      poster.alt = "";
      poster.className = "poster";
      poster.loading = "lazy";
      poster.onload = () => {
        if (!poster.isConnected) return;
        const backdrop = document.createElement("img");
        backdrop.alt = "";
        backdrop.className = "backdrop";
        backdrop.src = poster.src;
        poster.before(backdrop);
      };
      poster.onerror = () => poster.remove();
      poster.src = url;
      this.#stage.append(poster);
    }

    #play(clip, button) {
      const media = clip.youtubeId ? createFrame(clip) : createVideo(clip);
      this.#media = media;
      media.tabIndex = -1;
      media.setAttribute("aria-hidden", "true");
      button.before(media);
      this.toggleAttribute("data-playing", true);
      button.ariaLabel = "Stop " + clip.label;
      const poster = this.#stage.querySelector(".poster");
      if (poster) poster.hidden = true;

      if (media instanceof HTMLVideoElement) {
        media.onresize = () => {
          if (this.#media === media && media.videoWidth && media.videoHeight) {
            this.#stage.style.setProperty("--clip-ratio", media.videoWidth / media.videoHeight);
          }
        };
        const failed = () => {
          if (this.#media !== media) return;
          this.#stop();
          button.remove();
        };
        media.onended = () => {
          if (this.#media === media) this.#stop();
        };
        media.onerror = failed;
        void media.play().catch(failed);
      }
    }

    #stop() {
      if (!this.#media) return;
      if (this.#media instanceof HTMLVideoElement) this.#media.pause();
      this.#media.remove();
      this.#media = null;
      const poster = this.#stage.querySelector(".poster");
      if (poster) poster.hidden = false;
      const button = this.#stage.querySelector("button");
      this.#stage.style.removeProperty("--clip-ratio");
      this.removeAttribute("data-playing");
      button.ariaLabel = "Play " + this.#label;
    }
  }

  customElements.define(tagName, PlayablePoster);
})();
