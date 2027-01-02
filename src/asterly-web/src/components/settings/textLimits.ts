// Ceilings mirrored from the API, which rejects a longer text with 400. TextLimitDriftTests pins each one to the
// constant named beside it (issue 1091).

/** RoomsEndpoints.MaxRoomRulesLength */
export const ROOM_RULES_MAX_LENGTH = 4000
/** RoomsEndpoints.MaxRoomProjectContextLength */
export const ROOM_PROJECT_CONTEXT_MAX_LENGTH = 4000
/** RoomAutomationOverride.MaxTextLength */
export const AUTOMATION_TEXT_MAX_LENGTH = 4000
/** DefaultSkillCatalog.MaxInstructionsLength */
export const SKILL_INSTRUCTIONS_MAX_LENGTH = 4000
