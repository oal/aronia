# The media library

Upload assets, manage alt text and focal points, and check where each asset is used.

**Media** (under **Also on this site** in the panel) is the library for images, video, audio, and documents. It reflects the shared draft or the request you are working in. For storage and image transforms, see [Media and image transforms](/docs/topics/media).

> **Screenshot of the admin**
>
> 1. **Upload files:** upload or drop files anywhere on the page (requires upload and create permissions). If an asset type allows multiple sites and no site is selected, the dialog asks which site to use.
> 2. **Search and filters:** filter in the panel by title or alt text, file kind, status, **Edited by me**, or **Deleted**.
> 3. **Grid or list:** the list view shows each file's dimensions and size when available (a dash otherwise) and its last edit time.
> 4. **Status:** shows whether a file is published, has unpublished edits, or is a draft.

The list view shows a thumbnail beside each raster image and a file-extension icon for other file types. PDFs and videos have thumbnails too when the host [makes them](/docs/topics/media#thumbnails-of-pdfs-and-videos):

> **Screenshot of the admin**
>
> 1. **List:** displays each file's dimensions and size (when available), status, and last edit.

## Alt text and focal points

Select a file to view it on the stage with its fields in the drawer beside it. Available fields come from the asset type: built-in images have localized alt text and caption, video and audio have title and caption, and generic files have title and description. On raster images, set the **focal point** so cover crops keep the subject framed.

If an image is purely decorative, check **Decorative picture** in its fields or beside its alt text when selected in a field. Decorative images skip the missing-alt-text publish reminder and render with `alt=""` on front ends, suppressing any stored alt text.

> **Screenshot of the admin**
>
> 1. **Alt text:** describes the image for screen readers, per language.
> 2. **Focal point:** drag (or use arrow keys) to mark the part of a raster image that cover crops should keep in frame.
> 3. **The main action:** publishes your edits or shows that there is nothing to publish.

## Video and audio

Opening a video or audio file renders it on the stage with native browser controls and autoplay off.

- **Seeking:** you can jump to any point, in long files too.
- **Unsupported formats:** displays a notice with a **Download** link. Videos with no renderable picture (audio-only or unsupported video codec) keep playback controls and add a download note.
- **Leaving view:** playback pauses automatically when you navigate away or the stage is hidden.
- **Signed URLs:** valid until the end of the next hour for that single file. Signing out does not revoke an already issued URL.

## Choose a picture for a field

Click **Choose from Media…** on an image field to open the library over the editor. Pick an existing image (or upload a new one) and click **Use image** in the bar. You can edit alt text or toggle **Decorative picture** right beside the preview. Because both are stored on the asset itself, changes apply everywhere the image is used, and the admin shows the usage count.

If a field's referenced image or file was deleted, the field notes this and lets you pick a replacement.

## Where used

**Where used** in the drawer's **Details** tab lists every entry referencing the file across published content, drafts, and the active request.

Before you delete or unpublish a file, the admin shows [where it is used and what will happen](/docs/editor-guide/content#unpublish-or-delete). Deleting a file required by published content is blocked.

Source: https://getaronia.com/docs/editor-guide/media
