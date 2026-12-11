# Generic instance display: Pdbx model + CorDebugTypeParameter

Companion to `Pdbx.cs` and `CorDebugType.cs` in this directory. Captures the
reasoning behind displaying closed generic types (`Box<int>` rather than
``Box`1``) in Locals/Watch/Autos.

**Documentation policy:** source comments in this directory stay minimal —
one line flagging a non-obvious invariant, with a `see CorDebug/CLAUDE.md
"Section Title"` pointer left in the code.

---

## 1. `Pdbx.cs`'s `TypeSpec`/`TypeSpecArg` model

This file is a manually-synced mirror of
`nanoframework/metadata-processor`'s own `Pdbx.cs` (pulled in here as the
`metadata-processor` git submodule) — see that file's own header comment.
The full derivation of the model — why arguments are addressed by NanoCLR
token rather than CLR token, why classes need a name fallback, why bare
generic parameters (VAR/MVAR) get their own representation, and the
empirical Mono.Cecil findings behind all three — lives in
**`metadata-processor/MetadataProcessor.Shared/Pdbx/CLAUDE.md`** in that
repo. Keep this file's comments in sync with that copy's when either
changes.

Short version: a generic instance's own arguments can't reliably be
addressed by Cecil's `MetadataToken` (RID 0 for anything not backed by a
real PE `TypeSpec` row — most commonly a type used only as a field or
return type), so every reference here is a NanoCLR token instead, resolved
the same way the wire protocol already resolves them. Ordinary classes and
the open TypeDef carry a Cecil-name fallback (`ClassName`/
`GenericTypeDefName`) for the case where they're declared in a different
assembly than the TypeSpec, since this model has no `TypeRef` table. A bare
generic parameter (e.g. the `T` in `Pair<T,int>` used inside the generic
type `Container<T>` that declares `T`) is recorded explicitly
(`IsGenericParameter` + its own `TBL_GenericParam` token), not resolved as
if it were an ordinary class.

## 2. Consumer side: `CorDebugTypeParameter`

The CLR reports a generic instance as `DATATYPE_CLASS`/`DATATYPE_VALUETYPE`
with `HB_GenericInstance` set, `m_td` the open TypeDef and `m_ts` the closed
TypeSpec. `CorDebugTypeParameter.FromRuntimeValue` resolves `m_ts` to its
`Pdbx.TypeSpec` and walks `GenericArguments`, resolving each against the
*owning* assembly (the one that owns the TypeSpec, not the caller's), since
`TypeToken`/`GenericParamToken` are local-assembly tokens (§1).

Fails closed on the whole instance if *any* argument can't be resolved,
rather than rendering a name with holes — the caller
(`EnumerateTypeParameters`) then returns `E_NOTIMPL`, which is exactly the
behaviour that shipped before this feature, so an unresolvable instance
still renders as the open type rather than breaking.

`ClassFromRuntimeValue` (`CorDebugValue.cs`) deliberately keeps resolving
the class from `m_td` (the open TypeDef), not `m_ts`. `ICorDebugClass.GetToken`
must return a TypeDef token for `IMetaDataImport` to name the type; a
`CorDebugClass` built from a TypeSpec only carries a TypeSpec token. VS's
stock expression evaluator is what composes the closed display name, from
`GetClass` (open TypeDef) plus `EnumerateTypeParameters` (the arguments
above) — the extension never hands VS a pre-built type-name string.

A *nested* generic-instance argument (`TypeSpecArg.TypeToken` pointing at
another TypeSpec, §1) resolves through `GetClassFromNanoCLRToken`, which for
a TypeSpec token constructs `CorDebugClass(assembly, typeSpec)` —
`_pdbxClass` null, `_pdbxTypeSpec` set. `GetToken()`/`GetModule()` on that
instance resolve `_pdbxTypeSpec.GenericTypeDef` (local assembly, the common
case) or, when that's null, `GenericTypeDefName` through `ClassFromFullName`
(`ForeignOpenTypeClass`) and delegate to *that* class — together, so a
caller always gets a token and a module from the same metadata scope, never
this assembly's module paired with a foreign token. `ForeignOpenTypeClass`
can't recurse: `GetClassFromFullName` only ever searches `Classes`
(TypeDefs), so the class it returns is always `_pdbxClass`-backed, one hop.

## 3. Why `IsGenericInst` was not reused for the new flag

`RuntimeValue.IsGenericInst` (nf-debugger) reported the old, removed
`DATATYPE_GENERICINST` heap-block datatype. That datatype can no longer
occur, so `IsGenericInst` is now always `false` and `RuntimeValue_Generic`
(its only `true` implementation) is unreachable — both are dead code left
in place in nf-debugger, not deleted; only the two branches that *consumed*
them here in `CorDebugValue.cs` were removed (the `IsGenericInst` check that
routed to `CorDebugValueBoxedObject`, and the `DATATYPE_GENERICINST` branch
in `ClassFromRuntimeValue`).

Redefining `IsGenericInst` to mean the new `RuntimeValue.IsGenericInstance`
flag instead of deleting it would have revived the first of those two
branches, routing every generic instance through `CorDebugValueBoxedObject`
— wrong, since a generic instance is not boxed. The new flag has its own
name for exactly this reason.

## 4. Cross-assembly `ClassFromFullName` ambiguity

`CorDebugFunction.GetReturnEnumClass` (§5) knows the target assembly from the
TypeRef's resolution scope and searches only that one. The name-only
`CorDebugAppDomain.ClassFromFullName` is for
`CorDebugTypeParameter.Resolve`'s fallback for `TypeSpecArg.ClassName` (§1),
reached only *after* a local-token lookup against the owning assembly has
already failed — i.e. the class is expected to live in a *different* loaded
assembly than the one that owns the TypeSpec. Filtering the search to the
owning assembly's identity would therefore make this fallback always fail;
`TypeSpecArg.ClassName` carries no assembly identity to filter by anyway (it's
Cecil's bare `FullName`). Instead, if more than one loaded assembly declares
a class with that exact name, the method returns `null` (ambiguous) rather
than silently returning whichever assembly happened to be enumerated first —
same fail-closed philosophy as §2.

## 5. Enum display

Goal: Locals/Watch/DataTips show `MyEnum.Member` (or `A | B` for `[Flags]`),
not the underlying number.

What the device sends: an unboxed enum is a plain primitive heap block, so
`m_dt` is the underlying type (e.g. `DATATYPE_I4`). For locals, arguments,
fields and array elements, nanoCLR reads the declared type from the signature
and, when it is an enum, puts the enum's TypeDef in `m_td`
(`Debugging_Value_GetStack`/`GetField`/`GetArray` in nf-interpreter).
`CorDebugValue.CreateValue` sees `CorDebugClass.IsEnum` (from the pdbx) and
builds a `CorDebugValueObject`.

What VS needs: the stock expression evaluator types the value from
`ICorDebugValue2.GetExactType`. If that reports a primitive element type it
never asks for the class and formats a number. So `CorDebugValueObject`
re-implements `GetExactType` and, for an enum, returns
`CorDebugTypeParameter.ForEnum(m_class)`: `ELEMENT_TYPE_VALUETYPE` plus the enum
class. The member names and values are not needed in the PE or the pdbx: VS
reads them from the real assembly through `CorDebugAssembly.MetaDataImport`
(which opens the .dll next to the .pdbx). Without that .dll the stand-in
metadata drops the pdbx, `IsEnum` is false, and values show as numbers.

Companion changes on the same class: `IsValueClass` is true for an enum, and
`GetFieldValue` on an unboxed enum returns the primitive itself (its only
instance field is `value__`), not a failed field read on a primitive.

Function evaluation (property getters, method calls in Watch): nanoCLR stores
the result in the scratch pad as a bare primitive, with no signature to
recover the enum from, so `m_td` is the primitive's own type. The host knows
the called function: `CorDebugEval.CallFunction` keeps
`CorDebugFunction.GetReturnEnumClass()`, which reads the return type from the
method's CLR signature (`MetaData.Helper.MethodGetReturnValueTypeToken`). A
TypeDef resolves locally; a TypeRef resolves by name in the assembly its
resolution scope names (§4). The result is created with
`CorDebugValue.CreateValue(rtv, appDomain, declaredEnumClass)`. Any failure
falls back to the plain value, as does the stand-in metadata, which has no
signatures.

The same applies to `bool`, `char` and small integers, which can come back as
`Int32`: `CorDebugValueDeclaredPrimitive` presents them as the declared return
type.

Not typed, on purpose: eval-stack slots (VS doesn't display them, and typing
them would need IL type-flow analysis).

## 6. Frame type parameters

Without `ICorDebugILFrame2.EnumerateTypeParameters` VS types every `T` as
`object`, and editing a `T` local fails. The list is the declaring type's
arguments followed by the method's. They come from
`Engine.GetStackGenericContext`; when the device doesn't answer, or an argument
in its answer can't be resolved, class arguments are recovered from `this`
(instance methods where `this` is of the declaring type itself). If any argument
is unknown the frame reports `E_NOTIMPL`. Statics need only the class arguments,
so unknown method arguments don't block them.

## 7. Generic context

The device can't run or read anything in a generic type without being told the
instantiation. It is exchanged as a tree
(`Debugging_Stack_GenericContext.Node`); `CorDebugTypeParameter.FromNode` and
`ToNode` convert to and from `ICorDebugType`. Primitives, `string` and `object`
are identified by data type, enums and structs are `VALUETYPE`, arrays carry
their depth, and every class needs exactly one argument per generic parameter.
A primitive can reach `ToNode` with or without its class.

A class from an assembly without symbols has no known parameter count. It can
still be an argument when the count comes with it: a type built from a device
node, a value that isn't a generic instance, or explicit arguments.

- Function evaluation: VS passes the arguments to `CallParameterizedFunction`;
  `CorDebugEval.CreateEvalThread` uses `Engine.TryCreateGenericThread`. If the
  context is incomplete it throws: a plain thread would never finish the call
  and the debugger would disable further evaluations.
- Statics: `Engine.GetGenericStaticFieldValue`. The type comes from the
  `ICorDebugType` (or the frame). A refused read (no statics yet) reports
  `CORDBG_E_STATIC_VAR_NOT_AVAILABLE`.
- `ICorDebugClass2.GetParameterizedType` keeps the class and arguments, so VS's
  later calls on that type have them.

- Virtual and interface calls take the context of the method that actually
  runs. If that is another generic type, its arguments come from `this` when
  `this` is of exactly that type, else from `Engine.GetValueGenericContext`
  (overrides inherited from a generic base).
- Construction: `Engine.AllocateGenericObject`, then the constructor runs like
  any other generic call.
- A method returning `T` gets its enum typing from the type argument.
- A value whose instantiation has no TypeSpec in any assembly (e.g. the
  collection debug view VS constructs) arrives without one:
  `FromRuntimeValue` then asks `Engine.GetValueGenericContext`, which takes
  any method of the type.

The VS2019 copy doesn't have this: its debugger package lacks these commands.

## 8. Constructor evaluation

When an evaluation thread ends, nanoCLR clears the scratch pad slot it was
given and writes the return value there, or the exception. A constructor returns
nothing, so running it with the slot that holds the new object leaves the object
unreferenced: later calls on it get a null `this`. `CorDebugEval.NewObject`
allocates into one slot, runs the constructor with another, and returns the
allocated value unless the constructor threw.

Newer firmware keeps the object in the constructor's slot instead. The two slots
are still needed for firmware that clears it.

## 9. Null values

For a `null` literal the expression evaluator calls `ICorDebugEval.CreateValue`
with a reference element type and expects a null reference. nanoCLR has no
command to create one, so the scratch pad slot gets an object and is then
assigned null. Returning the object itself makes the call fail with
`CLR_E_WRONG_TYPE`.

## 10. Member tokens

`Pdbx` fields and methods carry their tokens in `Token`. The token properties
inherited from `ClassMember` are never set, so don't read them.
