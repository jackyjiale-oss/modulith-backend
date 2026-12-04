# Files module

## Purpose and boundaries

None.

## Endpoints

None.

## Domain model

None.

## Error codes

| Code | HTTP | `params` | Message (en) |
|---|---|---|---|
| `files.too_large` | 413 | — | The file is larger than the size allowed for its type. |
| `files.type_not_allowed` | 415 | — | This type of file is not allowed. |
| `files.content_mismatch` | 415 | — | The content of the file does not match its file name extension. |
| `files.malformed_upload` | 400 | — | The upload must contain exactly one non-empty file. |
| `files.quota_exceeded` | 409 | — | Storing this file would exceed your storage quota. |
| `files.not_available` | 409 | — | The file is not available. |
| `files.not_scanning` | 409 | — | The file is no longer being processed. |
| `files.not_found` | 404 | `id` | File '{id}' was not found. |

The codes are declared in `Domain/Files/FileErrors.cs`. Their messages are in `Resources/FilesErrorMessages.resx` (English) with `FilesErrorMessages.ms.resx` and `FilesErrorMessages.zh-Hans.resx`. `files.not_scanning` is a processing step meeting a file that is no longer `Scanning`; it is not returned to a caller of the upload.

## Events

None.

## Configuration

None.

## Data

None.

## Background processing

None.

## Observability

None.

## Testing

None.

## Changelog

None.
