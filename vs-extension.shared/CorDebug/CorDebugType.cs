//
// Copyright (c) .NET Foundation and Contributors
// Portions Copyright (c) Microsoft Corporation.  All rights reserved.
// See LICENSE file in the project root for full license information.
//

using CorDebugInterop;
using nanoFramework.Tools.Debugger;
using nanoFramework.Tools.Debugger.WireProtocol;
using System.Linq;

namespace nanoFramework.Tools.VisualStudio.Extension
{
    /// <summary>
    /// Summary description for CorDebugType.
    /// </summary>
    public class CorDebugTypeArray : ICorDebugType
    {
        CorDebugValueArray m_ValueArray;

        public CorDebugTypeArray(CorDebugValueArray valArray)
        {
            m_ValueArray = valArray;
        }

        int ICorDebugType.EnumerateTypeParameters(out ICorDebugTypeEnum ppTyParEnum)
        {
            ppTyParEnum = null;
            return COM_HResults.E_NOTIMPL;
        }

        int ICorDebugType.GetType(out CorElementType ty)
        {
            // This is for arrays. ELEMENT_TYPE_SZARRAY - means single demensional array.
            ty = CorElementType.ELEMENT_TYPE_SZARRAY;
            return COM_HResults.S_OK;
        }

        int ICorDebugType.GetRank(out uint pnRank)
        {
            // ELEMENT_TYPE_SZARRAY - means single demensional array.
            pnRank = 1;
            return COM_HResults.S_OK;
        }

        int ICorDebugType.GetClass(out ICorDebugClass ppClass)
        {
            ppClass = CorDebugValue.ClassFromRuntimeValue(m_ValueArray.RuntimeValue, m_ValueArray.AppDomain);
            return COM_HResults.S_OK;
        }

        /*
         *  The function ICorDebugType.GetFirstTypeParameter returns the type 
         *  of element in the array.
         *  It control viewing of arrays elements in the watch window of debugger.
         */
        int ICorDebugType.GetFirstTypeParameter(out ICorDebugType value)
        {
            value = new CorDebugGenericType(CorElementType.ELEMENT_TYPE_CLASS, m_ValueArray.RuntimeValue, m_ValueArray.AppDomain);
            return COM_HResults.S_OK;
        }

        int ICorDebugType.GetStaticFieldValue(uint fieldDef, ICorDebugFrame pFrame, out ICorDebugValue ppValue)
        {
            ppValue = null;
            return COM_HResults.E_NOTIMPL;
        }

        int ICorDebugType.GetBase(out ICorDebugType pBase)
        {
            pBase = null;
            return COM_HResults.E_NOTIMPL;
        }
    }

    public class CorDebugGenericType : ICorDebugType
    {
        CorElementType m_elemType;
        public RuntimeValue m_rtv;
        public CorDebugAppDomain m_appDomain;

        public CorDebugAssembly Assembly
        {
            [System.Diagnostics.DebuggerHidden]
            get;
        }

        public Engine Engine
        {
            [System.Diagnostics.DebuggerHidden]
            get { return this.Process?.Engine; }
        }

        public CorDebugProcess Process
        {
            [System.Diagnostics.DebuggerHidden]
            get { return this.Assembly?.Process; }
        }

        public CorDebugAppDomain AppDomain
        {
            [System.Diagnostics.DebuggerHidden]
            get
            {
                if (m_appDomain != null)
                {
                    return m_appDomain;
                }
                else
                {
                    return this.Assembly?.AppDomain;
                }
            }
        }

        // This is used to resolve values into types when we know the appdomain, but not the assembly.
        public CorDebugGenericType(CorElementType elemType, RuntimeValue rtv, CorDebugAppDomain appDomain)
        {
            m_elemType = elemType;
            m_rtv = rtv;
            m_appDomain = appDomain;
        }

        // This constructor is used exclusively for resolving potentially (but never really) generic classes into fully specified types.
        // Generics are not supported (yet) but we still need to be able to convert classes into fully specified types.      
        public CorDebugGenericType(CorElementType elemType, RuntimeValue rtv, CorDebugAssembly assembly)
        {
            m_elemType = elemType;
            m_rtv = rtv;
            Assembly = assembly;
        }

        // Supplies VS's stock expression evaluator with the closed generic's type arguments, turning
        // Box`1 into Box<int> in Locals/Watch/Autos. See CorDebug/CLAUDE.md.
        int ICorDebugType.EnumerateTypeParameters(out ICorDebugTypeEnum ppTyParEnum)
        {
            ppTyParEnum = null;

            ICorDebugType[] typeParameters = CorDebugTypeParameter.FromRuntimeValue(m_rtv, AppDomain);

            if (typeParameters == null)
            {
                return COM_HResults.E_NOTIMPL;
            }

            ppTyParEnum = new CorDebugEnum(
                typeParameters,
                typeof(ICorDebugType),
                typeof(ICorDebugTypeEnum)) as ICorDebugTypeEnum;

            return COM_HResults.S_OK;
        }

        internal void GetTypeInfo(out CorElementType elementType, out CorDebugClass cls, out ICorDebugType[] arguments)
        {
            elementType = m_elemType;

            cls = m_elemType == CorElementType.ELEMENT_TYPE_CLASS || m_elemType == CorElementType.ELEMENT_TYPE_VALUETYPE
                ? CorDebugValue.ClassFromRuntimeValue(m_rtv, AppDomain)
                : null;

            arguments = CorDebugTypeParameter.FromRuntimeValue(m_rtv, AppDomain);
        }

        int ICorDebugType.GetType(out CorElementType ty)
        {
            // Return CorElementType element type.
            ty = m_elemType;
            return COM_HResults.S_OK;
        }

        int ICorDebugType.GetRank(out uint pnRank)
        {
            // Not an array. Thus rank is zero
            pnRank = 0;
            return COM_HResults.S_OK;
        }

        int ICorDebugType.GetClass(out ICorDebugClass ppClass)
        {
            ppClass = CorDebugValue.ClassFromRuntimeValue(m_rtv, AppDomain);
            return COM_HResults.S_OK;
        }

        int ICorDebugType.GetFirstTypeParameter(out ICorDebugType value)
        {
            // For non-arrays there is not first parameter.
            value = null;
            return COM_HResults.E_NOTIMPL;
        }

        int ICorDebugType.GetStaticFieldValue(uint fieldDef, ICorDebugFrame pFrame, out ICorDebugValue ppValue)
        {
            CorDebugClass cls = CorDebugValue.ClassFromRuntimeValue(m_rtv, AppDomain);

            if (cls == null)
            {
                ppValue = null;
                return COM_HResults.E_FAIL;
            }

            if (cls.NumGenericParams > 0)
            {
                return cls.GetGenericStaticFieldValue(fieldDef, CorDebugTypeParameter.FromRuntimeValue(m_rtv, AppDomain), out ppValue);
            }

            return ((ICorDebugClass)cls).GetStaticFieldValue(fieldDef, pFrame, out ppValue);
        }

        int ICorDebugType.GetBase(out ICorDebugType pBase)
        {
            pBase = null;
            return COM_HResults.E_NOTIMPL;
        }
    }

    // See CorDebug/CLAUDE.md "Generic context".
    public class CorDebugTypeParameter : ICorDebugType
    {
        private readonly CorElementType _elementType;
        private readonly CorDebugClass _class;

        // type arguments of a generic class, or the element type of an SZARRAY; null when none
        private readonly ICorDebugType[] _arguments;

        // set when the arguments, even none, are the ones the device reported
        private bool _fromDevice;

        private CorDebugTypeParameter(CorElementType elementType, CorDebugClass cls, ICorDebugType[] arguments = null)
        {
            _elementType = elementType;
            _class = cls;
            _arguments = arguments != null && arguments.Length > 0 ? arguments : null;
        }

        internal static CorDebugTypeParameter ForClass(CorElementType elementType, CorDebugClass cls, ICorDebugType[] arguments)
        {
            return new CorDebugTypeParameter(elementType, cls, (ICorDebugType[])arguments?.Clone());
        }

        internal static CorDebugTypeParameter FromNode(Commands.Debugging_Stack_GenericContext.Node node, CorDebugAppDomain appDomain)
        {
            if (node == null)
            {
                return null;
            }

            CorDebugClass cls = null;
            ICorDebugType[] arguments = null;

            if (!_primitiveElementTypes.TryGetValue(node.DataType, out CorElementType elementType))
            {
                cls = nanoCLR_TypeSystem.CorDebugClassFromTypeIndex(node.TypeDefIndex, appDomain);

                if (cls == null)
                {
                    return null;
                }

                elementType = cls.IsEnum || node.DataType == nanoClrDataType.DATATYPE_VALUETYPE
                    ? CorElementType.ELEMENT_TYPE_VALUETYPE
                    : CorElementType.ELEMENT_TYPE_CLASS;

                if (node.Arguments != null && node.Arguments.Count > 0)
                {
                    arguments = new ICorDebugType[node.Arguments.Count];

                    for (int i = 0; i < arguments.Length; i++)
                    {
                        arguments[i] = FromNode(node.Arguments[i], appDomain);

                        if (arguments[i] == null)
                        {
                            return null;
                        }
                    }
                }
            }

            var type = new CorDebugTypeParameter(elementType, cls, arguments) { _fromDevice = true };

            for (int level = 0; level < node.ArrayLevels; level++)
            {
                type = new CorDebugTypeParameter(CorElementType.ELEMENT_TYPE_SZARRAY, null, new ICorDebugType[] { type });
            }

            return type;
        }

        internal static Commands.Debugging_Stack_GenericContext.Node ToNode(ICorDebugType type, CorDebugAppDomain appDomain)
        {
            CorElementType elementType;
            CorDebugClass cls;
            ICorDebugType[] arguments;
            bool arityKnown;

            if (type is CorDebugTypeParameter parameter)
            {
                elementType = parameter._elementType;
                cls = parameter._class;
                arguments = parameter._arguments;
                arityKnown = parameter._fromDevice || arguments != null;
            }
            else if (type is CorDebugGenericType generic)
            {
                generic.GetTypeInfo(out elementType, out cls, out arguments);
                arityKnown = arguments != null || generic.m_rtv?.IsGenericInstance == false;
            }
            else
            {
                return null;
            }

            if (elementType == CorElementType.ELEMENT_TYPE_SZARRAY)
            {
                var element = arguments?.Length == 1 ? ToNode(arguments[0], appDomain) : null;

                if (element == null || element.ArrayLevels == byte.MaxValue)
                {
                    return null;
                }

                return new Commands.Debugging_Stack_GenericContext.Node(
                    element.TypeDefIndex,
                    element.DataType,
                    (byte)(element.ArrayLevels + 1),
                    element.Arguments);
            }

            foreach (var primitive in _primitiveElementTypes)
            {
                if (cls == null ? primitive.Value == elementType : cls.PdbxClass?.Name == PrimitiveClassName(primitive.Key))
                {
                    CorDebugClass primitiveClass = cls ?? appDomain.ClassFromFullName(PrimitiveClassName(primitive.Key));

                    return primitiveClass == null
                        ? null
                        : new Commands.Debugging_Stack_GenericContext.Node(primitiveClass.TypeDef_Index, primitive.Key);
                }
            }

            // See CorDebug/CLAUDE.md "Generic context".
            if (cls == null || (cls.PdbxClass == null && (cls.HasSymbols || !arityKnown)))
            {
                return null;
            }

            return ClassNode(
                cls,
                elementType == CorElementType.ELEMENT_TYPE_VALUETYPE || cls.IsValueType,
                arguments,
                cls.PdbxClass == null ? arguments?.Length ?? 0 : cls.NumGenericParams,
                appDomain);
        }

        internal static Commands.Debugging_Stack_GenericContext.Node ToDeclaringTypeNode(CorDebugClass cls, ICorDebugType[] arguments)
        {
            return cls.PdbxClass == null ? null : ClassNode(cls, cls.IsValueType, arguments, cls.NumGenericParams, cls.AppDomain);
        }

        private static Commands.Debugging_Stack_GenericContext.Node ClassNode(
            CorDebugClass cls,
            bool isValueType,
            ICorDebugType[] arguments,
            int arity,
            CorDebugAppDomain appDomain)
        {
            if ((arguments?.Length ?? 0) != arity)
            {
                return null;
            }

            var argumentNodes = new Commands.Debugging_Stack_GenericContext.Node[arity];

            for (int i = 0; i < argumentNodes.Length; i++)
            {
                argumentNodes[i] = ToNode(arguments[i], appDomain);

                if (argumentNodes[i] == null)
                {
                    return null;
                }
            }

            return new Commands.Debugging_Stack_GenericContext.Node(
                cls.TypeDef_Index,
                isValueType ? nanoClrDataType.DATATYPE_VALUETYPE : nanoClrDataType.DATATYPE_CLASS,
                0,
                argumentNodes);
        }

        private static string PrimitiveClassName(nanoClrDataType dataType)
        {
            switch (dataType)
            {
                case nanoClrDataType.DATATYPE_BOOLEAN: return "System.Boolean";
                case nanoClrDataType.DATATYPE_CHAR: return "System.Char";
                case nanoClrDataType.DATATYPE_I1: return "System.SByte";
                case nanoClrDataType.DATATYPE_U1: return "System.Byte";
                case nanoClrDataType.DATATYPE_I2: return "System.Int16";
                case nanoClrDataType.DATATYPE_U2: return "System.UInt16";
                case nanoClrDataType.DATATYPE_I4: return "System.Int32";
                case nanoClrDataType.DATATYPE_U4: return "System.UInt32";
                case nanoClrDataType.DATATYPE_I8: return "System.Int64";
                case nanoClrDataType.DATATYPE_U8: return "System.UInt64";
                case nanoClrDataType.DATATYPE_R4: return "System.Single";
                case nanoClrDataType.DATATYPE_R8: return "System.Double";
                case nanoClrDataType.DATATYPE_STRING: return "System.String";
                case nanoClrDataType.DATATYPE_OBJECT: return "System.Object";
                default: return "System.Void";
            }
        }

        internal static CorDebugTypeParameter ForPrimitive(CorElementType elementType)
        {
            return new CorDebugTypeParameter(elementType, null);
        }

        internal static CorDebugTypeParameter ForEnum(CorDebugClass enumClass)
        {
            return new CorDebugTypeParameter(CorElementType.ELEMENT_TYPE_VALUETYPE, enumClass);
        }

        // Primitive TypeSpecArg.PrimitiveType names to CorElementType. Anything absent fails to resolve.
        private static readonly System.Collections.Generic.Dictionary<nanoClrDataType, CorElementType> _primitiveElementTypes =
            new System.Collections.Generic.Dictionary<nanoClrDataType, CorElementType>
            {
                { nanoClrDataType.DATATYPE_VOID, CorElementType.ELEMENT_TYPE_VOID },
                { nanoClrDataType.DATATYPE_BOOLEAN, CorElementType.ELEMENT_TYPE_BOOLEAN },
                { nanoClrDataType.DATATYPE_CHAR, CorElementType.ELEMENT_TYPE_CHAR },
                { nanoClrDataType.DATATYPE_I1, CorElementType.ELEMENT_TYPE_I1 },
                { nanoClrDataType.DATATYPE_U1, CorElementType.ELEMENT_TYPE_U1 },
                { nanoClrDataType.DATATYPE_I2, CorElementType.ELEMENT_TYPE_I2 },
                { nanoClrDataType.DATATYPE_U2, CorElementType.ELEMENT_TYPE_U2 },
                { nanoClrDataType.DATATYPE_I4, CorElementType.ELEMENT_TYPE_I4 },
                { nanoClrDataType.DATATYPE_U4, CorElementType.ELEMENT_TYPE_U4 },
                { nanoClrDataType.DATATYPE_I8, CorElementType.ELEMENT_TYPE_I8 },
                { nanoClrDataType.DATATYPE_U8, CorElementType.ELEMENT_TYPE_U8 },
                { nanoClrDataType.DATATYPE_R4, CorElementType.ELEMENT_TYPE_R4 },
                { nanoClrDataType.DATATYPE_R8, CorElementType.ELEMENT_TYPE_R8 },
                { nanoClrDataType.DATATYPE_STRING, CorElementType.ELEMENT_TYPE_STRING },
                { nanoClrDataType.DATATYPE_OBJECT, CorElementType.ELEMENT_TYPE_OBJECT },
            };

        // Null when rtv is not a generic instance or any argument can't be resolved -- callers report
        // E_NOTIMPL in that case, so the type renders as the open generic instead.
        internal static ICorDebugType[] FromRuntimeValue(RuntimeValue rtv, CorDebugAppDomain appDomain)
        {
            if (rtv == null || appDomain == null || !rtv.IsGenericInstance)
            {
                return null;
            }

            return FromTypeSpec(rtv, appDomain) ?? FromDevice(rtv, appDomain);
        }

        // See CorDebug/CLAUDE.md "Generic context".
        private static ICorDebugType[] FromDevice(RuntimeValue rtv, CorDebugAppDomain appDomain)
        {
            CorDebugClass cls = CorDebugValue.ClassFromRuntimeValue(rtv, appDomain);

            var method = cls?.PdbxClass?.Methods?.FirstOrDefault();

            if (method == null || cls.NumGenericParams == 0)
            {
                return null;
            }

            var node = appDomain.Engine.GetValueGenericContext(
                rtv,
                nanoCLR_TypeSystem.ClassMemberIndexFromnanoCLRToken(method.Token.NanoCLRToken, cls.Assembly));

            if (node?.Arguments == null || node.Arguments.Count != cls.NumGenericParams)
            {
                return null;
            }

            ICorDebugType[] arguments = node.Arguments.Select(n => (ICorDebugType)FromNode(n, appDomain)).ToArray();

            return arguments.Contains(null) ? null : arguments;
        }

        private static ICorDebugType[] FromTypeSpec(RuntimeValue rtv, CorDebugAppDomain appDomain)
        {
            CorDebugClass typeSpecClass = nanoCLR_TypeSystem.CorDebugClassFromTypeSpec(
                rtv.GenericTypeSpec,
                appDomain);

            TypeSpec typeSpec = typeSpecClass?.PdbxTypeSpec;

            if (typeSpec == null || !typeSpec.IsGenericInstance || typeSpec.GenericArguments == null)
            {
                return null;
            }

            CorDebugAssembly owningAssembly = typeSpecClass.Assembly;

            ICorDebugType[] arguments = new ICorDebugType[typeSpec.GenericArguments.Count];

            for (int i = 0; i < arguments.Length; i++)
            {
                CorDebugTypeParameter argument = Resolve(typeSpec.GenericArguments[i], owningAssembly, appDomain);

                if (argument == null)
                {
                    return null;
                }

                arguments[i] = argument;
            }

            return arguments;
        }

        private static CorDebugTypeParameter Resolve(TypeSpecArg argument, CorDebugAssembly owningAssembly, CorDebugAppDomain appDomain)
        {
            if (argument.IsPrimitive)
            {
                if (!System.Enum.TryParse(argument.PrimitiveType, out nanoClrDataType dataType) ||
                    !_primitiveElementTypes.TryGetValue(dataType, out CorElementType elementType))
                {
                    return null;
                }

                return new CorDebugTypeParameter(elementType, null);
            }

            if (argument.IsGenericParameter)
            {
                return null;
            }

            CorDebugClass cls = null;

            if (argument.TypeToken != null && owningAssembly != null)
            {
                cls = owningAssembly.GetClassFromNanoCLRToken(argument.TypeToken.NanoCLRToken);
            }

            if (cls == null && !string.IsNullOrEmpty(argument.ClassName) && appDomain != null)
            {
                cls = appDomain.ClassFromFullName(argument.ClassName);
            }

            if (cls == null)
            {
                return null;
            }

            ICorDebugType[] nestedArguments = null;
            TypeSpec nested = cls.PdbxTypeSpec;

            if (nested?.GenericArguments != null)
            {
                CorDebugAssembly nestedAssembly = cls.Assembly;

                cls = nested.GenericTypeDef != null
                    ? nestedAssembly.GetClassFromNanoCLRToken(nested.GenericTypeDef.NanoCLRToken)
                    : appDomain?.ClassFromFullName(nested.GenericTypeDefName);

                if (cls == null)
                {
                    return null;
                }

                nestedArguments = new ICorDebugType[nested.GenericArguments.Count];

                for (int i = 0; i < nestedArguments.Length; i++)
                {
                    nestedArguments[i] = Resolve(nested.GenericArguments[i], nestedAssembly, appDomain);

                    if (nestedArguments[i] == null)
                    {
                        return null;
                    }
                }
            }

            return new CorDebugTypeParameter(
                cls.IsEnum || cls.IsValueType ? CorElementType.ELEMENT_TYPE_VALUETYPE : CorElementType.ELEMENT_TYPE_CLASS,
                cls,
                nestedArguments);
        }

        int ICorDebugType.GetType(out CorElementType ty)
        {
            ty = _elementType;
            return COM_HResults.S_OK;
        }

        int ICorDebugType.GetClass(out ICorDebugClass ppClass)
        {
            ppClass = _class;

            return _class == null ? COM_HResults.E_FAIL : COM_HResults.S_OK;
        }

        int ICorDebugType.EnumerateTypeParameters(out ICorDebugTypeEnum ppTyParEnum)
        {
            ppTyParEnum = null;

            if (_arguments == null)
            {
                return COM_HResults.E_NOTIMPL;
            }

            ppTyParEnum = new CorDebugEnum(
                _arguments,
                typeof(ICorDebugType),
                typeof(ICorDebugTypeEnum)) as ICorDebugTypeEnum;

            return COM_HResults.S_OK;
        }

        int ICorDebugType.GetFirstTypeParameter(out ICorDebugType value)
        {
            value = _arguments?[0];
            return value == null ? COM_HResults.E_NOTIMPL : COM_HResults.S_OK;
        }

        int ICorDebugType.GetRank(out uint pnRank)
        {
            pnRank = _elementType == CorElementType.ELEMENT_TYPE_SZARRAY ? 1u : 0u;
            return COM_HResults.S_OK;
        }

        int ICorDebugType.GetStaticFieldValue(uint fieldDef, ICorDebugFrame pFrame, out ICorDebugValue ppValue)
        {
            if (_class == null)
            {
                ppValue = null;
                return COM_HResults.E_NOTIMPL;
            }

            return _class.NumGenericParams > 0
                ? _class.GetGenericStaticFieldValue(fieldDef, _arguments, out ppValue)
                : ((ICorDebugClass)_class).GetStaticFieldValue(fieldDef, pFrame, out ppValue);
        }

        int ICorDebugType.GetBase(out ICorDebugType pBase)
        {
            pBase = null;
            return COM_HResults.E_NOTIMPL;
        }
    }
}
