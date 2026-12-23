using System.Runtime.InteropServices;

namespace Sunfleck.Development;

// libclang's stable C ABI. Only the disposable worker process loads this library.
internal static class ClangApi
{
    internal readonly record struct Cursor(int Kind, int Data, nint A, nint B, nint C);
    internal readonly record struct Location(nint A, nint B, uint Offset);
    internal readonly record struct CXType(int Kind, nint A, nint B);
    internal readonly record struct Text(nint Value, uint Flags)
    {
        public override string ToString()
        {
            try
            {
                return Marshal.PtrToStringUTF8(clang_getCString(this)) ?? "";
            }
            finally
            {
                clang_disposeString(this);
            }
        }
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int Visitor(Cursor child, Cursor parent, nint data);

    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint clang_createIndex(int excludePch, int displayDiagnostics);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void clang_disposeIndex(nint index);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint clang_CompilationDatabase_fromDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string directory, out int error);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint clang_CompilationDatabase_getAllCompileCommands(nint db);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void clang_CompilationDatabase_dispose(nint db);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int clang_CompileCommands_getSize(nint commands);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint clang_CompileCommands_getCommand(nint commands, int index);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void clang_CompileCommands_dispose(nint commands);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Text clang_CompileCommand_getDirectory(nint command);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Text clang_CompileCommand_getFilename(nint command);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int clang_CompileCommand_getNumArgs(nint command);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Text clang_CompileCommand_getArg(nint command, int index);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint clang_parseTranslationUnit(nint index, [MarshalAs(UnmanagedType.LPUTF8Str)] string file, nint[] args, int count, nint unsaved, int files, int options);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void clang_disposeTranslationUnit(nint translationUnit);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint clang_getNumDiagnostics(nint unit);
    internal readonly record struct Unsaved(nint File, nint Content, CULong Length);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int clang_reparseTranslationUnit(nint unit, int count, [In] Unsaved[] changes, uint options);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint clang_getDiagnostic(nint unit, uint index);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint clang_getDiagnosticSeverity(nint diagnostic);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void clang_disposeDiagnostic(nint diagnostic);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Text clang_getDiagnosticSpelling(nint diagnostic);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint clang_CXXMethod_isVirtual(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Cursor clang_getTranslationUnitCursor(nint translationUnit);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int clang_visitChildren(Cursor parent, Visitor visitor, nint context);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Text clang_getCursorSpelling(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Text clang_getCursorDisplayName(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Text clang_getCursorUSR(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Cursor clang_getCursorSemanticParent(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Cursor clang_getCanonicalCursor(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Cursor clang_getCursorReferenced(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Cursor clang_getCursorDefinition(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int clang_isCursorDefinition(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Location clang_getCursorLocation(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void clang_getSpellingLocation(Location location, out nint file, out int line, out int column, out int offset);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Text clang_getFileName(nint file);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int clang_getCXXAccessSpecifier(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int clang_CXXMethod_isStatic(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int clang_Cursor_getNumArguments(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Cursor clang_Cursor_getArgument(Cursor cursor, int index);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern CXType clang_getCursorType(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern CXType clang_getCursorResultType(Cursor cursor);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern CXType clang_getCanonicalType(CXType type);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern Text clang_getTypeSpelling(CXType type);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int clang_isConstQualifiedType(CXType type);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint clang_getCString(Text value);
    [DllImport("libclang", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void clang_disposeString(Text value);
}
