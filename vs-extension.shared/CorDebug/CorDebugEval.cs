//
// Copyright (c) .NET Foundation and Contributors
// Portions Copyright (c) Microsoft Corporation.  All rights reserved.
// See LICENSE file in the project root for full license information.
//

using CorDebugInterop;
using nanoFramework.Tools.Debugger;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace nanoFramework.Tools.VisualStudio.Extension
{
    public class CorDebugEval : ICorDebugEval, ICorDebugEval2
    {
        const int SCRATCH_PAD_INDEX_NOT_INITIALIZED = -1;

        bool _fActive;
        CorDebugThread _threadReal;
        CorDebugThread _threadVirtual;
        CorDebugAppDomain _appDomain;
        int _iScratchPad;
        CorDebugValue _resultValue;
        EvalResult _resultType;
        bool _fException;

        CorDebugClass _declaredEnumClass;
        CorElementType _declaredPrimitive;

        CorDebugValue _constructedObject;

        public enum EvalResult
        {
            NotFinished,
            Complete,
            Abort,
            Exception,
        }
        
        public CorDebugEval (CorDebugThread thread) 
        {
            _appDomain = thread.Chain.ActiveFrame.AppDomain;
            _threadReal = thread;
            _resultType = EvalResult.NotFinished;
            ResetScratchPadLocation ();            
        }

        public CorDebugThread ThreadVirtual
        {
            get { return _threadVirtual; }
        }

        public CorDebugThread ThreadReal
        {
            get { return _threadReal; }
        }

        public Engine Engine
        {
            get { return Process.Engine; }
        }

        public CorDebugProcess Process
        {
            get { return _threadReal.Process; }
        }

        public CorDebugAppDomain AppDomain
        {
            get { return _appDomain; }
        }

        private CorDebugValue GetResultValue ()
        {
            if (_resultValue == null && _resultType != EvalResult.Exception)
            {
                _resultValue = _constructedObject;
            }

            if (_resultValue == null)
            {
                _resultValue = Process.ScratchPad.GetValue (
                    _iScratchPad,
                    _appDomain,
                    _resultType == EvalResult.Complete ? _declaredEnumClass : null,
                    _resultType == EvalResult.Complete ? _declaredPrimitive : default(CorElementType));
            }

            return _resultValue;
        }

        private int GetScratchPadLocation ()
        {
            if (_iScratchPad == SCRATCH_PAD_INDEX_NOT_INITIALIZED)
            {
                _iScratchPad = Process.ScratchPad.ReserveScratchBlock ();
            }

            return _iScratchPad;
        }

        private void ResetScratchPadLocation()
        {
            _iScratchPad = SCRATCH_PAD_INDEX_NOT_INITIALIZED;
            _resultValue = null;
            _declaredEnumClass = null;
            _declaredPrimitive = default(CorElementType);
            _constructedObject = null;
        }

        public void StoppedOnUnhandledException()
        {
            /*
             * store the fact that this eval ended with an exception
             * the exception will be stored in the scratch pad by nanoCLR
             * but the event to cpde should wait to be queued until the eval
             * thread completes.  At that time, the information is lost as to
             * the fact that the result was an exception (rather than the function returning
             * an object of type exception. Hence, this flag.
            */
            _fException = true;
        }

        public void EndEval (EvalResult resultType, bool fSynchronousEval)
        {
            try
            {
                //This is used to avoid deadlock.  Suspend commands synchronizes on this.Process                
                Process.SuspendCommands(true);

                Debug.Assert(Utility.FImplies(fSynchronousEval, !_fActive));

                if (fSynchronousEval || _fActive)  //what to do if the eval isn't active anymore??
                {
                    bool fKillThread = false;

                    if (_threadVirtual != null)
                    {
                        if (_threadReal.GetLastCorDebugThread() != _threadVirtual)
                            throw new ArgumentException();

                        _threadReal.RemoveVirtualThread(_threadVirtual);
                    }

                    //Stack frames don't appear if they are not refreshed
                    if (fSynchronousEval)
                    {
                        for (CorDebugThread thread = _threadReal; thread != null; thread = thread.NextThread)
                        {
                            thread.RefreshChain();
                        }
                    }

                    if(_fException)
                    {
                        resultType = EvalResult.Exception;
                    }

                    //Check to see if we are able to EndEval -- is this the last virtual thread?
                    _fActive = false;
                    _resultType = resultType;
                    switch (resultType)
                    {
                        case EvalResult.Complete:
                            Process.EnqueueEvent(new ManagedCallbacks.ManagedCallbackEval(_threadReal, this, ManagedCallbacks.ManagedCallbackEval.EventType.EvalComplete));
                            break;

                        case EvalResult.Exception:
                            Process.EnqueueEvent(new ManagedCallbacks.ManagedCallbackEval(_threadReal, this, ManagedCallbacks.ManagedCallbackEval.EventType.EvalException));                             
                            break;

                        case EvalResult.Abort:
                            fKillThread = true;
                            /* WARNING!!!!
                             * If we do not give VS a EvalComplete message within 3 seconds of them calling ICorDebugEval::Abort then VS will attempt a RudeAbort
                             * and will display a scary error message about a serious internal debugger error and ignore all future debugging requests, among other bad things.
                             */
                            Process.EnqueueEvent(new ManagedCallbacks.ManagedCallbackEval(_threadReal, this, ManagedCallbacks.ManagedCallbackEval.EventType.EvalComplete));
                            break;
                    }

                    if (fKillThread && _threadVirtual != null)
                    {
                        Engine.KillThread(_threadVirtual.ID);
                    }

                    if (resultType == EvalResult.Abort)
                    {
                        Process.PauseExecution();
                    }
                }
            }
            finally
            {
                Process.SuspendCommands(false);
            }
        }

        private uint GetTypeDef_Index(CorElementType elementType, ICorDebugClass pElementClass)
        {
            uint tdIndex;

            if (pElementClass != null)
            {
                tdIndex = ((CorDebugClass)pElementClass).TypeDef_Index;
            }
            else
            {
                CorDebugProcess.BuiltinType builtInType = Process.ResolveBuiltInType(elementType);
                tdIndex = builtInType.GetClass(_appDomain).TypeDef_Index;
            }

            return tdIndex;
        }
        
        // See CorDebug/CLAUDE.md "Generic context".
        private uint CreateEvalThread(CorDebugFunction function, uint md, ICorDebugType[] typeArguments, ICorDebugValue[] args)
        {
            typeArguments = typeArguments ?? new ICorDebugType[0];

            ICorDebugType[] classArguments = typeArguments.Take(function.Class.NumGenericParams).ToArray();
            ICorDebugType[] methodArguments = typeArguments.Skip(function.Class.NumGenericParams).ToArray();

            CorDebugFunction target = md == function.MethodDef_Index
                ? function
                : nanoCLR_TypeSystem.CorDebugFunctionFromMethodIndex(md, AppDomain) ?? function;

            if (target.Class.PdbxClass != function.Class.PdbxClass)
            {
                classArguments = new ICorDebugType[0];
            }

            CorDebugClass cls = target.Class;
            int classCount = cls.NumGenericParams;
            int methodCount = (int)target.NumGenericParams;

            if (classCount + methodCount == 0)
            {
                return Engine.CreateThread(md, GetScratchPadLocation(), _threadReal.ID);
            }

            if (classArguments.Length != classCount && target.IsInstance && args.Length > 0)
            {
                RuntimeValue thisValue = ((CorDebugValue)args[0]).RuntimeValue;

                if (CorDebugValue.ClassFromRuntimeValue(thisValue, AppDomain)?.PdbxClass == cls.PdbxClass)
                {
                    classArguments = CorDebugTypeParameter.FromRuntimeValue(thisValue, AppDomain) ?? classArguments;
                }
            }

            var declaringType = classCount > 0 ? CorDebugTypeParameter.ToDeclaringTypeNode(cls, classArguments) : null;
            var methodNodes = methodArguments.Select(t => CorDebugTypeParameter.ToNode(t, AppDomain)).ToArray();

            if (classCount > 0 && declaringType == null && target.IsInstance && args.Length > 0)
            {
                declaringType = Engine.GetValueGenericContext(((CorDebugValue)args[0]).RuntimeValue, md);

                if (declaringType?.Arguments != null)
                {
                    classArguments = declaringType.Arguments.Select(n => (ICorDebugType)CorDebugTypeParameter.FromNode(n, AppDomain)).ToArray();
                }
            }

            if ((classCount > 0 && declaringType == null)
                || methodNodes.Length != methodCount
                || methodNodes.Contains(null)
                || !Engine.TryCreateGenericThread(md, GetScratchPadLocation(), _threadReal.ID, declaringType, methodNodes, out uint pid))
            {
                throw new ArgumentException("nanoCLR cannot call this generic function with these type arguments");
            }

            _declaredEnumClass = _declaredEnumClass ?? target.GetReturnEnumClass(classArguments, methodArguments);
            _declaredPrimitive = target.GetReturnElementType(classArguments, methodArguments);

            return pid;
        }

        private void AllocateInstance(CorDebugClass cls, ICorDebugType[] typeArguments)
        {
            if (cls.NumGenericParams == 0)
            {
                Engine.AllocateObject(GetScratchPadLocation(), cls.TypeDef_Index);
                return;
            }

            var type = CorDebugTypeParameter.ToDeclaringTypeNode(cls, typeArguments?.Take(cls.NumGenericParams).ToArray());

            if (type == null || Engine.AllocateGenericObject(GetScratchPadLocation(), type) == null)
            {
                throw new ArgumentException("nanoCLR cannot create an instance of this generic type");
            }
        }

        #region ICorDebugEval Members

        int ICorDebugEval.IsActive (out int pbActive)
        {
            pbActive = Boolean.BoolToInt (_fActive);

            return COM_HResults.S_OK;
        }

        int ICorDebugEval.GetThread( out ICorDebugThread ppThread )
        {
            ppThread = _threadReal;

            return COM_HResults.S_OK;
        }

        int ICorDebugEval.GetResult( out ICorDebugValue ppResult )
        {
            switch (_resultType)
            {
                case EvalResult.Exception:
                case EvalResult.Complete:
                    ppResult = GetResultValue ();
                    break;
                default:
                    ppResult = null;
                    throw new ArgumentException ();
            }

            return COM_HResults.S_OK;
        }

        int ICorDebugEval.NewArray(CorElementType elementType, ICorDebugClass pElementClass, uint rank, ref uint dims, ref uint lowBounds)
        {         
            if(rank != 1) return COM_HResults.E_FAIL;

            Process.SetCurrentAppDomain(AppDomain);
            uint tdIndex = GetTypeDef_Index(elementType, pElementClass);
            Engine.AllocateArray(GetScratchPadLocation(), tdIndex, 1, (int)dims);
            EndEval (EvalResult.Complete, true);

            return COM_HResults.S_OK;
        }

        int ICorDebugEval.CallFunction( ICorDebugFunction pFunction, uint nArgs, ICorDebugValue[] ppArgs )
        {
            return CallFunction(pFunction, null, nArgs, ppArgs);
        }

        private int CallFunction(ICorDebugFunction pFunction, ICorDebugType[] typeArguments, uint nArgs, ICorDebugValue[] ppArgs)
        {
            try
            {
                //CreateThread will cause a thread create event to occur.  This is a virtual thread, so 
                //we need to suspend processing of nanoCLR commands until we have created the thread ourselves
                //and the processing of a new virtual thread will be ignored.
                Process.SuspendCommands (true);

                //need to flush the breakpoints in case new breakpoints were waiting until process was resumed.
                Process.UpdateBreakpoints ();   

                Debug.Assert (nArgs == ppArgs.Length);
                Debug.Assert (Process.IsExecutionPaused);

                CorDebugFunction function = (CorDebugFunction)pFunction;

                // See CorDebug/CLAUDE.md "Enum display".
                _declaredEnumClass = function.GetReturnEnumClass();
                _declaredPrimitive = function.GetReturnElementType();

                uint md = function.MethodDef_Index;
                if(function.IsVirtual && function.IsInstance)
                {
                    Debug.Assert(nArgs > 0);
                    
                    md = Engine.GetVirtualMethod(function.MethodDef_Index, ((CorDebugValue)ppArgs[0]).RuntimeValue);
                }

                Process.SetCurrentAppDomain(AppDomain);

                //Send the selected thread ID to the device so calls that use Thread.CurrentThread work as the user expects.
                uint pid = CreateEvalThread(function, md, typeArguments, ppArgs);

                if (pid == uint.MaxValue)
                {
                    throw new ArgumentException("nanoCLR cannot call this function.  Possible reasons include: ByRef arguments not supported");
                }

                //If anything below fails, we need to clean up by killing the thread
                if (nArgs > 0)
                {
                    List<RuntimeValue> stackFrameValues = Engine.GetStackFrameValueAll(pid, 0, function.NumArg, Engine.StackValueKind.Argument);

                    for (int iArg = 0; iArg < nArgs; iArg++)
                    {
                        CorDebugValue valueSource = (CorDebugValue)ppArgs[iArg];
                        CorDebugValue valueDestination = CorDebugValue.CreateValue (stackFrameValues[iArg], _appDomain);

                        if (valueDestination.RuntimeValue.Assign(valueSource.RuntimeValue) == null)
                        {
                            throw new ArgumentException("nanoCLR cannot set argument " + iArg);
                        }
                    }
                }

                _threadVirtual = new CorDebugThread (Process, pid, this);
                _threadReal.AttachVirtualThread (_threadVirtual);
                Debug.Assert (!_fActive);
                _fActive = true;                

                //It is possible that a hard breakpoint is hit, the first line of the function
                //to evaluate.  If that is the case, than breakpoints need to be drained so the 
                //breakpoint event is fired, to avoid a race condition, where cpde resumes 
                //execution to start the function eval before it gets the breakpoint event
                //This is primarily due to the difference in behaviour of the nanoCLR and the desktop.
                //In the desktop, the hard breakpoint will not get hit until execution is resumed.
                //The nanoCLR can hit the breakpoint during the Thread_Create call.
                
                Process.DrainBreakpoints();
            }
            finally
            {
                Process.SuspendCommands (false);    
            }

            return COM_HResults.S_OK;
        }

        int ICorDebugEval.NewString( string @string )
        {
            Process.SetCurrentAppDomain(AppDomain);
            
            //changing strings is dependant on this method working....
            Engine.AllocateString(GetScratchPadLocation(), @string);
            EndEval (EvalResult.Complete, true);

            return COM_HResults.S_OK;
        }

        int ICorDebugEval.NewObjectNoConstructor( ICorDebugClass pClass )
        {
            return NewObjectNoConstructor(pClass, null);
        }

        private int NewObjectNoConstructor(ICorDebugClass pClass, ICorDebugType[] typeArguments)
        {
            Process.SetCurrentAppDomain(AppDomain);
            AllocateInstance((CorDebugClass)pClass, typeArguments);
            EndEval (EvalResult.Complete, true);

            return COM_HResults.S_OK;
        }

        int ICorDebugEval.CreateValue(CorElementType elementType, ICorDebugClass pElementClass, out ICorDebugValue ppValue)
        {
            // See CorDebug/CLAUDE.md "Null values".
            bool isNull = elementType == CorElementType.ELEMENT_TYPE_CLASS
                || elementType == CorElementType.ELEMENT_TYPE_OBJECT
                || elementType == CorElementType.ELEMENT_TYPE_STRING;

            uint tdIndex = isNull
                ? GetTypeDef_Index(CorElementType.ELEMENT_TYPE_CLASS, null)
                : GetTypeDef_Index(elementType, pElementClass);

            Process.SetCurrentAppDomain(AppDomain);
            Engine.AllocateObject(GetScratchPadLocation (), tdIndex);

            if (isNull)
            {
                Engine.GetScratchPadValue(GetScratchPadLocation ()).Assign((RuntimeValue)null);
            }

            ppValue = GetResultValue ();
            ResetScratchPadLocation ();

            return COM_HResults.S_OK;
        }

        int ICorDebugEval.NewObject( ICorDebugFunction pConstructor, uint nArgs, ICorDebugValue[] ppArgs )
        {
            return NewObject(pConstructor, null, nArgs, ppArgs);
        }

        private int NewObject(ICorDebugFunction pConstructor, ICorDebugType[] typeArguments, uint nArgs, ICorDebugValue[] ppArgs)
        {
            Debug.Assert (nArgs == ppArgs.Length);

            CorDebugFunction f = (CorDebugFunction)pConstructor;
            CorDebugClass c = f.Class;

            Process.SetCurrentAppDomain(AppDomain);
            AllocateInstance(c, typeArguments);
            
            ICorDebugValue[] args = new ICorDebugValue[nArgs + 1];

            // See CorDebug/CLAUDE.md "Constructor evaluation".
            _constructedObject = GetResultValue ();
            _iScratchPad = Process.ScratchPad.ReserveScratchBlock ();
            _resultValue = null;

            args[0] = _constructedObject;
            ppArgs.CopyTo (args, 1);
            CallFunction(pConstructor, typeArguments, (uint)args.Length, args);

            return COM_HResults.S_OK;
        }

        int ICorDebugEval.Abort ()
        {
            EndEval (EvalResult.Abort, false);

            return COM_HResults.S_OK;
        }

        #endregion

        #region ICorDebugEval2 Members

        int ICorDebugEval2.CallParameterizedFunction(ICorDebugFunction pFunction, uint nTypeArgs, ICorDebugType[] ppTypeArgs, uint nArgs, ICorDebugValue[] ppArgs)
        {
            return CallFunction(pFunction, ppTypeArgs, nArgs, ppArgs);
        }

        int ICorDebugEval2.CreateValueForType(ICorDebugType pType, out ICorDebugValue ppValue)
        {
            CorElementType type;
            ICorDebugClass cls;

            pType.GetType( out type );
            pType.GetClass( out cls );

            return ((ICorDebugEval)this).CreateValue(type, cls, out ppValue);
        }

        int ICorDebugEval2.NewParameterizedObject(ICorDebugFunction pConstructor, uint nTypeArgs, ICorDebugType[] ppTypeArgs, uint nArgs, ICorDebugValue[] ppArgs)
        {
            return NewObject(pConstructor, ppTypeArgs, nArgs, ppArgs);
        }

        int ICorDebugEval2.NewParameterizedObjectNoConstructor(ICorDebugClass pClass, uint nTypeArgs, ICorDebugType[] ppTypeArgs)
        {
            return NewObjectNoConstructor(pClass, ppTypeArgs);
        }

        int ICorDebugEval2.NewParameterizedArray(ICorDebugType pElementType, uint rank, ref uint dims, ref uint lowBounds)
        {
            CorElementType type;
            ICorDebugClass cls;

            pElementType.GetType(out type);
            pElementType.GetClass(out cls);

            return ((ICorDebugEval)this).NewArray(type, cls, rank, dims, lowBounds);
        }

        int ICorDebugEval2.NewStringWithLength(string @string, uint uiLength)
        {
            string strVal = @string.Substring(0, (int)uiLength);
            
            return ((ICorDebugEval)this).NewString(strVal);
        }

        int ICorDebugEval2.RudeAbort()
        {
            return ((ICorDebugEval)this).Abort();
        }

        #endregion
    }
}
