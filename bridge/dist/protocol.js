// Wire protocol between the bridge and the Unity plugin (see docs/protocol.md).
export const PROTOCOL_VERSION = 1;
/** Max line length the bridge accepts from the plugin (screenshots arrive as base64). */
export const MAX_LINE_BYTES = 32 * 1024 * 1024;
