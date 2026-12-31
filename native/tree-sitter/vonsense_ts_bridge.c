#include <tree_sitter/api.h>
#include <stddef.h>

_Static_assert(sizeof(TSNode) == 32 && offsetof(TSNode, id) == 16 && offsetof(TSNode, tree) == 24, "TSNode ABI");
_Static_assert(sizeof(TSPoint) == 8 && offsetof(TSPoint, column) == 4, "TSPoint ABI");
_Static_assert(sizeof(TSTreeCursor) == 32 && offsetof(TSTreeCursor, id) == 8 &&
               offsetof(TSTreeCursor, context) == 16, "TSTreeCursor ABI");

#ifdef _WIN32
#define API
#else
#define API __attribute__((visibility("default")))
#endif

API void vs_root(const TSTree *tree, TSNode *out) { *out = ts_tree_root_node(tree); }
API void vs_parent(const TSNode *node, TSNode *out) { *out = ts_node_parent(*node); }
API void vs_child(const TSNode *node, uint32_t index, bool named, TSNode *out) {
    *out = named ? ts_node_named_child(*node, index) : ts_node_child(*node, index);
}
API void vs_field(const TSNode *node, const char *name, uint32_t length, TSNode *out) {
    *out = ts_node_child_by_field_name(*node, name, length);
}
API bool vs_eq(const TSNode *a, const TSNode *b) { return ts_node_eq(*a, *b); }
API void vs_cursor_new(const TSNode *node, TSTreeCursor *out) { *out = ts_tree_cursor_new(*node); }
API void vs_cursor_node(const TSTreeCursor *cursor, TSNode *out) { *out = ts_tree_cursor_current_node(cursor); }
API void vs_cursor_reset(TSTreeCursor *cursor, const TSNode *node) { ts_tree_cursor_reset(cursor, *node); }
API const char * vs_type(const TSNode *node) { return ts_node_type(*node); }
API uint32_t vs_start_byte(const TSNode *node) { return ts_node_start_byte(*node); }
API uint32_t vs_end_byte(const TSNode *node) { return ts_node_end_byte(*node); }
API TSPoint vs_start_point(const TSNode *node) { return ts_node_start_point(*node); }
API TSPoint vs_end_point(const TSNode *node) { return ts_node_end_point(*node); }
API bool vs_has_error(const TSNode *node) { return ts_node_has_error(*node); }
API bool vs_is_error(const TSNode *node) { return ts_node_is_error(*node); }
API bool vs_is_missing(const TSNode *node) { return ts_node_is_missing(*node); }
API bool vs_is_named(const TSNode *node) { return ts_node_is_named(*node); }
API uint32_t vs_child_count(const TSNode *node) { return ts_node_child_count(*node); }
API uint32_t vs_named_child_count(const TSNode *node) { return ts_node_named_child_count(*node); }
