import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import '../../../src/Magpie.Extensions.PlayablePosters/Assets/playable-poster.js';

describe('playable gallery poster', () => {
    let poster: HTMLElement;
    let root: ShadowRoot;

    beforeEach(() => {
        vi.spyOn(HTMLMediaElement.prototype, 'play').mockResolvedValue(undefined);
        vi.spyOn(HTMLMediaElement.prototype, 'pause').mockImplementation(() => {});
        poster = document.createElement('magpie-playable-poster');
        poster.dataset.magpieDeclaresPreviews = 'true';
        poster.dataset.magpiePosterUrl = 'https://example.com/poster.jpg';
        poster.dataset.magpiePreviewUrl = 'https://example.com/clip.mp4';
        poster.dataset.magpiePreviewTitle = 'Trailer';
        document.body.append(poster);
        root = poster.shadowRoot!;
    });

    afterEach(() => {
        poster.remove();
        vi.restoreAllMocks();
    });

    it('uses the loaded poster for the backdrop', () => {
        const image = root.querySelector<HTMLImageElement>('.poster')!;
        expect(root.querySelector('.backdrop')).toBeNull();
        image.dispatchEvent(new Event('load'));
        expect(root.querySelector('.backdrop')).toHaveAttribute('src', 'https://example.com/poster.jpg');
    });

    it('keeps the preview available if the poster fails to load', () => {
        root.querySelector('.poster')!.dispatchEvent(new Event('error'));
        expect(root.querySelector('img')).toBeNull();
        expect(root.querySelector('button')).toHaveAccessibleName('Play Trailer');
    });

    it.each([
        ['magpieDeclaresPreviews', 'false'],
        ['magpiePreviewUrl', ''],
        ['magpiePreviewUrl', 'javascript:alert(1)'],
        ['magpiePreviewUrl', 'https://youtube.com/watch?v=bad/id'],
        ['magpiePreviewEmbedKind', 'unknown'],
    ])('leaves the poster alone for %s set to %s', (key, value) => {
        poster.dataset[key] = value;
        expect(root.querySelector('.poster')).not.toBeNull();
        expect(root.querySelector('button')).toBeNull();
    });

    it('plays a muted inline video and restores the poster on the next click', () => {
        const openTile = vi.fn();
        poster.addEventListener('click', openTile);
        const button = root.querySelector('button')!;
        expect(button).toHaveAccessibleName('Play Trailer');
        button.click();

        const video = root.querySelector('video')!;
        expect(video.src).toBe('https://example.com/clip.mp4');
        expect(video.muted).toBe(true);
        expect(video.playsInline).toBe(true);
        expect(button).toHaveAccessibleName('Stop Trailer');
        expect(root.querySelector('.poster')).toHaveAttribute('hidden');
        video.muted = false;
        video.dispatchEvent(new Event('volumechange'));
        expect(video.muted).toBe(true);

        button.click();
        expect(video.pause).toHaveBeenCalledOnce();
        expect(root.querySelector('video')).toBeNull();
        expect(root.querySelector('.poster')).not.toHaveAttribute('hidden');
        expect(button).toHaveAccessibleName('Play Trailer');
        expect(openTile).not.toHaveBeenCalled();
    });

    it('uses a sandboxed, muted YouTube player and removes it on stop', () => {
        poster.dataset.magpiePreviewUrl = 'https://www.youtube.com/watch?v=abc123';
        poster.dataset.magpiePreviewEmbedKind = 'youtube';
        const button = root.querySelector('button')!;
        button.click();

        const frame = root.querySelector('iframe')!;
        expect(frame.src).toMatch(/^https:\/\/www\.youtube-nocookie\.com\/embed\/abc123\?/);
        expect(new URL(frame.src).searchParams.get('mute')).toBe('1');
        expect(frame).toHaveAttribute('sandbox', 'allow-scripts allow-same-origin allow-presentation');
        expect(button).toHaveAccessibleName('Stop Trailer');
        button.click();
        expect(root.querySelector('iframe')).toBeNull();
        expect(button).toHaveAccessibleName('Play Trailer');
    });

    it('restores the controls when the preview ends', () => {
        const button = root.querySelector('button')!;
        button.click();
        root.querySelector('video')!.dispatchEvent(new Event('ended'));
        expect(button).toHaveAccessibleName('Play Trailer');
        expect(root.querySelector('.poster')).not.toHaveAttribute('hidden');
    });

    it('keeps the play control available without toggling selection', () => {
        const selectTile = vi.fn();
        poster.dataset.magpieSelectionMode = 'true';
        poster.addEventListener('click', selectTile);
        const button = root.querySelector('button')!;
        button.click();
        expect(root.querySelector('video')).not.toBeNull();
        expect(poster).toHaveAttribute('data-playing');
        button.click();
        expect(poster).not.toHaveAttribute('data-playing');
        expect(button).toHaveAccessibleName('Play Trailer');
        expect(selectTile).not.toHaveBeenCalled();
    });

    it('ignores a late failure from an earlier play attempt', async () => {
        vi.mocked(HTMLMediaElement.prototype.play).mockRejectedValueOnce(new Error('Aborted'));
        const button = root.querySelector('button')!;
        button.click();
        const oldVideo = root.querySelector('video')!;
        button.click();
        button.click();
        oldVideo.dispatchEvent(new Event('ended'));
        await Promise.resolve();
        expect(root.querySelector('video')).not.toBeNull();
        expect(button).toHaveAccessibleName('Stop Trailer');
        expect(root.querySelector('.poster')).toHaveAttribute('hidden');
    });

    it('restores the poster and removes a broken preview', async () => {
        vi.mocked(HTMLMediaElement.prototype.play).mockRejectedValueOnce(new Error('Unavailable'));
        root.querySelector('button')!.click();
        await Promise.resolve();
        expect(root.querySelector('button, video')).toBeNull();
        expect(root.querySelector('.poster')).not.toHaveAttribute('hidden');
    });

    it('stops playback when removed from the gallery', () => {
        root.querySelector('button')!.click();
        const video = root.querySelector('video')!;
        poster.remove();
        expect(video.pause).toHaveBeenCalledOnce();
        expect(root.querySelector('video')).toBeNull();
    });
});
