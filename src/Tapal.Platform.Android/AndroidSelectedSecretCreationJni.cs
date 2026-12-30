using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Java.Interop;

namespace Tapal.Platform.Android;

// The exact private creation group retains this leaf before attachment or JNI.
// All creation and cached native retirement run on its one actual live worker.
// No Java object is wrapped in a managed peer; runtime/preferences are borrowed.
internal sealed class AndroidSelectedSecretCreationJni
{
    private const string SaveFailure = "Android Keystore could not save the requested Tapal secret.";
    private readonly ISharedPreferences preferences;
    private readonly string name;
    private readonly string alias;
    private readonly string version;
    private readonly NativeReference[] references = CreateReferences(64);
    private readonly NativeReference[] throwableReferences = CreateReferences(256);
    private readonly ManagedResource[] managed = CreateManaged(128);
    private readonly TaskCompletionSource<bool> physicalCompletion = NewCompletion();
    private readonly NativeFailureDiagnostic nativeFailure = new();
    private readonly InvalidOperationException mappedNativeFailure;
    private string? actualProducedValue;
    private IntPtr actualVm;
    private JniRuntime? actualRuntime;
    private int jniVersion;
    private VmFunctions? vmFunctions;
    private int? getEnvironmentStatus;
    private int? attachStatus;
    private int? detachStatus;
    private bool attachmentAttempted;
    private bool ownsAttachment;
    private bool borrowedAttachment;
    private VmAttachArguments attachArguments;
    private NativeReference? actualGeneratedMasterKey;
    private bool detachStarted;
    private readonly TaskCompletionSource<bool> detachCompletion = NewCompletion();
    private readonly TaskCompletionSource<bool> attachmentCompletion = NewCompletion();
    internal bool? ActualCommitResult { get; private set; }
    internal bool ActualGeneratedMasterKey => actualGeneratedMasterKey is not null;
    private readonly InvalidOperationException unconfirmed = new("The actual Android JNI retirement is unconfirmed.");
    private Thread? producerThread;
    private IntPtr environment;
    private NativeFunctions? functions;
    private ManagedResource? arguments;
    private int referenceCount;
    private int throwableCount;
    private int managedCount;
    private bool creationStarted;
    private bool closeStarted;
    private bool diagnosticConversion;
    private Exception? firstBodyFailure;
    private Exception? firstRetirementFailure;
    private Exception? uncertainExceptionClear;

    internal AndroidSelectedSecretCreationJni(ISharedPreferences preferences, string name, string alias, string version)
    {
        this.preferences = preferences;
        this.name = name;
        this.alias = alias;
        this.version = version;
        // Allocated before the SDK producer: a native A cannot be lost because
        // a managed Throwable wrapper/message/cause allocation fails afterward.
        mappedNativeFailure = new InvalidOperationException(SaveFailure, nativeFailure);
    }

    // Caller runs this memory-only borrow before Thread.Start. It creates no
    // environment, local reference, peer wrapper or VM attachment.
    internal void CaptureRuntime()
    {
        actualRuntime = JniRuntime.CurrentRuntime;
        actualVm = actualRuntime.InvocationPointer;
        jniVersion = (int)actualRuntime.JniVersion;
        attachArguments.Version = jniVersion;
        if (actualVm == IntPtr.Zero) throw new InvalidOperationException("Android's actual Java VM is unavailable.");
    }

    internal void AttachOnProducerThread()
    {
        producerThread = Thread.CurrentThread;
        try
        {
            vmFunctions = new VmFunctions(actualVm);
            getEnvironmentStatus = vmFunctions.GetEnv(actualVm, out environment, jniVersion);
            if (getEnvironmentStatus == 0 && environment != IntPtr.Zero)
            {
                // Never detach an attachment issued by the runtime. Its final
                // managed-thread exit remains a build/runtime qualification.
                borrowedAttachment = true;
            }
            else if (getEnvironmentStatus == -2 && environment == IntPtr.Zero)
            {
                attachmentAttempted = true;
                attachStatus = vmFunctions.AttachCurrentThread(actualVm, out environment, ref attachArguments);
                if (attachStatus != 0 || environment == IntPtr.Zero) throw unconfirmed;
                ownsAttachment = true;
            }
            else if (getEnvironmentStatus == -3 && environment == IntPtr.Zero)
            {
                // JNI_EVERSION: the actual GetEnv return created no attachment.
                attachmentCompletion.TrySetResult(true);
                throw new PlatformNotSupportedException("Android's actual Java VM rejected its configured JNI version.");
            }
            else throw unconfirmed;
            attachmentCompletion.TrySetResult(true);
        }
        catch (Exception error)
        {
            // Preserve actual out/status and attachment attempt on unknown
            // native return. A faulting managed call does not prove absence.
            if (attachmentAttempted || environment != IntPtr.Zero)
                RecordRetirementFailure(error);
            attachmentCompletion.TrySetException(error);
            throw;
        }
    }

    internal string Create(string candidate, Func<Exception, Exception> classifyUncertainWrite)
    {
        if (creationStarted || closeStarted || !ReferenceEquals(producerThread, Thread.CurrentThread))
            throw new InvalidOperationException("The actual Android JNI creation is already admitted or on another thread.");
        creationStarted = true;
        try
        {
            RequireCompleted(attachmentCompletion.Task);
            functions = new NativeFunctions(environment);
            arguments = AllocateBytes(24);
            Pin(arguments);
            var nameBytes = EncodeUtf8(name);
            var digest = AllocateBytes(32);
            SHA256.HashData(nameBytes.Bytes!, digest.Bytes!);
            var storageKey = Convert.ToHexString(digest.Bytes!);
            var aad = EncodeUtf8(storageKey);
            var plaintext = EncodeUtf8(candidate);
            var preferencesHandle = ((IJavaPeerable)preferences).PeerReference.Handle;
            if (preferencesHandle == IntPtr.Zero) throw new InvalidOperationException("Android's actual preference peer is unavailable.");
            var preferenceClass = GetObjectClass(preferencesHandle);
            var getAll = GetMethod(preferenceClass.Value, "getAll", "()Ljava/util/Map;");
            SetArguments();
            var records = CallObject(preferencesHandle, getAll);
            if (records.Value == IntPtr.Zero) throw new InvalidOperationException("Android secure storage could not inspect its existing records.");
            var recordsClass = GetObjectClass(records.Value);
            var size = GetMethod(recordsClass.Value, "size", "()I");
            SetArguments();
            var recordsCount = CallInt(records.Value, size);

            var keyStoreClass = FindClass("java/security/KeyStore");
            var getKeyStore = GetMethod(keyStoreClass.Value, "getInstance", "(Ljava/lang/String;)Ljava/security/KeyStore;", isStatic: true);
            var providerName = NewString("AndroidKeyStore");
            SetArguments(providerName.Value);
            var keyStore = CallStaticObject(keyStoreClass.Value, getKeyStore);
            if (keyStore.Value == IntPtr.Zero) throw new InvalidOperationException("Android Keystore is unavailable.");
            var load = GetMethod(keyStoreClass.Value, "load", "(Ljava/io/InputStream;[C)V");
            SetArguments(IntPtr.Zero, IntPtr.Zero);
            CallVoid(keyStore.Value, load);
            var getKey = GetMethod(keyStoreClass.Value, "getKey", "(Ljava/lang/String;[C)Ljava/security/Key;");
            var aliasText = NewString(alias);
            SetArguments(aliasText.Value, IntPtr.Zero);
            var key = CallObject(keyStore.Value, getKey);
            if (key.Value == IntPtr.Zero)
            {
                if (recordsCount != 0)
                    throw new InvalidOperationException("Android secure storage's master key is unavailable. Existing secret records were preserved.");
                var generatorClass = FindClass("javax/crypto/KeyGenerator");
                var getGenerator = GetMethod(generatorClass.Value, "getInstance", "(Ljava/lang/String;Ljava/lang/String;)Ljavax/crypto/KeyGenerator;", isStatic: true);
                var algorithm = NewString("AES");
                SetArguments(algorithm.Value, providerName.Value);
                var generator = CallStaticObject(generatorClass.Value, getGenerator);
                if (generator.Value == IntPtr.Zero) throw new InvalidOperationException("Android Keystore AES key generation is unavailable.");
                var builderClass = FindClass("android/security/keystore/KeyGenParameterSpec$Builder");
                var builderConstructor = GetMethod(builderClass.Value, "<init>", "(Ljava/lang/String;I)V");
                SetArguments(aliasText.Value);
                Marshal.WriteInt32(arguments!.Pointer, 8, 3); // PURPOSE_ENCRYPT | PURPOSE_DECRYPT.
                var builder = NewObject(builderClass.Value, builderConstructor);
                var stringClass = FindClass("java/lang/String");
                var mode = NewString("GCM");
                var modes = NewStringArray(stringClass.Value, mode.Value);
                var setModes = GetMethod(builderClass.Value, "setBlockModes", "([Ljava/lang/String;)Landroid/security/keystore/KeyGenParameterSpec$Builder;");
                SetArguments(modes.Value);
                _ = CallObject(builder.Value, setModes);
                var padding = NewString("NoPadding");
                var paddings = NewStringArray(stringClass.Value, padding.Value);
                var setPadding = GetMethod(builderClass.Value, "setEncryptionPaddings", "([Ljava/lang/String;)Landroid/security/keystore/KeyGenParameterSpec$Builder;");
                SetArguments(paddings.Value);
                _ = CallObject(builder.Value, setPadding);
                var build = GetMethod(builderClass.Value, "build", "()Landroid/security/keystore/KeyGenParameterSpec;");
                SetArguments();
                var specification = CallObject(builder.Value, build);
                if (specification.Value == IntPtr.Zero) throw new InvalidOperationException("Android Keystore AES key generation is unavailable.");
                var initialize = GetMethod(generatorClass.Value, "init", "(Ljava/security/spec/AlgorithmParameterSpec;)V");
                SetArguments(specification.Value);
                CallVoid(generator.Value, initialize);
                var generate = GetMethod(generatorClass.Value, "generateKey", "()Ljavax/crypto/SecretKey;");
                SetArguments();
                key = CallObject(generator.Value, generate, observeActual: actual =>
                {
                    if (actual.Local == IntPtr.Zero) return;
                    actualGeneratedMasterKey = actual;
                });
                if (key.Value == IntPtr.Zero) throw new InvalidOperationException("Android Keystore did not create Tapal's master key.");
            }
            var cipherClass = FindClass("javax/crypto/Cipher");
            var getCipher = GetMethod(cipherClass.Value, "getInstance", "(Ljava/lang/String;)Ljavax/crypto/Cipher;", isStatic: true);
            var cipherName = NewString("AES/GCM/NoPadding");
            SetArguments(cipherName.Value);
            var cipher = CallStaticObject(cipherClass.Value, getCipher);
            if (cipher.Value == IntPtr.Zero) throw new InvalidOperationException("Android Keystore AES-GCM is unavailable.");
            var init = GetMethod(cipherClass.Value, "init", "(ILjava/security/Key;)V");
            SetArguments(IntPtr.Zero, key.Value);
            Marshal.WriteInt32(arguments!.Pointer, 0, 1); // Cipher.ENCRYPT_MODE; provider supplies original default IV.
            CallVoid(cipher.Value, init);
            var getIv = GetMethod(cipherClass.Value, "getIV", "()[B");
            SetArguments();
            var iv = CallObject(cipher.Value, getIv, isByteArray: true);
            if (iv.Value == IntPtr.Zero) throw new InvalidOperationException("Android Keystore did not create an initialization vector.");
            PrepareArrayZeroing(iv);
            var copiedIv = CopyByteArray(iv);
            var aadArray = NewByteArray(aad);
            var updateAad = GetMethod(cipherClass.Value, "updateAAD", "([B)V");
            SetArguments(aadArray.Value);
            CallVoid(cipher.Value, updateAad);
            var plaintextArray = NewByteArray(plaintext);
            var doFinal = GetMethod(cipherClass.Value, "doFinal", "([B)[B");
            SetArguments(plaintextArray.Value);
            var ciphertext = CallObject(cipher.Value, doFinal, isByteArray: true);
            if (ciphertext.Value == IntPtr.Zero) throw new InvalidOperationException("Android Keystore did not encrypt the requested secret.");
            PrepareArrayZeroing(ciphertext);
            var copiedCiphertext = CopyByteArray(ciphertext);
            var payload = string.Join(':', version, Convert.ToBase64String(copiedIv.Bytes!), Convert.ToBase64String(copiedCiphertext.Bytes!));
            var keyText = NewString(storageKey);
            var payloadText = NewString(payload);
            var edit = GetMethod(preferenceClass.Value, "edit", "()Landroid/content/SharedPreferences$Editor;");
            SetArguments();
            var editor = CallObject(preferencesHandle, edit);
            if (editor.Value == IntPtr.Zero) throw new InvalidOperationException("Android secure storage could not begin a private update.");
            // Exactly the original uncertain-write catch: editor acquisition is
            // outside; PutString and synchronous Commit are inside. No retry.
            try
            {
                var editorClass = GetObjectClass(editor.Value);
                var putString = GetMethod(editorClass.Value, "putString", "(Ljava/lang/String;Ljava/lang/String;)Landroid/content/SharedPreferences$Editor;");
                SetArguments(keyText.Value, payloadText.Value);
                _ = CallObject(editor.Value, putString);
                var commit = GetMethod(editorClass.Value, "commit", "()Z");
                SetArguments();
                ActualCommitResult = CallBoolean(editor.Value, commit, observeActual: value => ActualCommitResult = value);
                if (ActualCommitResult != true)
                    throw new InvalidOperationException("Android secure storage did not commit the requested secret.");
            }
            catch (Exception error) { throw classifyUncertainWrite(error); }
            actualProducedValue = candidate;
            return actualProducedValue;
        }
        catch (InvalidOperationException error) { firstBodyFailure ??= error; throw; }
        catch (Exception error)
        {
            firstBodyFailure ??= error;
            InvalidOperationException mapped;
            try { mapped = new InvalidOperationException(SaveFailure, error); }
            catch (Exception allocationFailure)
            {
                RecordRetirementFailure(allocationFailure);
                ExceptionDispatchInfo.Capture(error).Throw();
                throw;
            }
            throw mapped;
        }
    }

    private int CallInt(IntPtr target, IntPtr method)
    {
        var pending = ReserveThrowable();
        var actual = functions!.CallIntMethodA(environment, target, method, arguments!.Pointer);
        CheckPending(pending);
        return actual;
    }

    private bool CallBoolean(IntPtr target, IntPtr method, Action<bool> observeActual)
    {
        var pending = ReserveThrowable();
        var actual = functions!.CallBooleanMethodA(environment, target, method, arguments!.Pointer) != 0;
        observeActual(actual); // Known primitive return precedes Throwable conversion.
        CheckPending(pending);
        return actual;
    }

    private NativeReference NewStringArray(IntPtr stringClass, IntPtr exactString)
    {
        var actual = ReserveReference();
        var pending = ReserveThrowable();
        actual.Local = functions!.NewObjectArray(environment, 1, stringClass, IntPtr.Zero);
        CheckPending(pending);
        Promote(actual);
        if (actual.Value == IntPtr.Zero) throw new InvalidOperationException("An actual Android JNI string array is unavailable.");
        var pendingSet = ReserveThrowable();
        functions.SetObjectArrayElement(environment, actual.Value, 0, exactString);
        CheckPending(pendingSet);
        return actual;
    }

    private ManagedResource CopyByteArray(NativeReference actual)
    {
        var copied = AllocateBytes(actual.ArrayLength);
        Pin(copied);
        if (copied.Bytes!.Length != 0)
        {
            var pending = ReserveThrowable();
            functions!.GetByteArrayRegion(environment, actual.Value, 0, copied.Bytes.Length, copied.Pointer);
            CheckPending(pending);
        }
        return copied;
    }

    internal void DetachOwnedAttachmentOnProducerThread()
    {
        if (!ReferenceEquals(producerThread, Thread.CurrentThread)) throw unconfirmed;
        if (detachStarted) { RequireCompleted(detachCompletion.Task); return; }
        detachStarted = true;
        try
        {
            RequirePhysicalRetirementCompleted();
            // A failed attachment factory is never inferred absent from status.
            RequireCompleted(attachmentCompletion.Task);
            if (ownsAttachment)
            {
                detachStatus = vmFunctions!.DetachCurrentThread(actualVm);
                if (detachStatus != 0) throw unconfirmed;
                ownsAttachment = false;
                environment = IntPtr.Zero;
            }
            else if (!borrowedAttachment && environment != IntPtr.Zero) throw unconfirmed;
            // Borrowed attachment normal exit requires final Android runtime
            // qualification; this operation never detaches the runtime owner.
            detachCompletion.TrySetResult(true);
        }
        catch (Exception error) { RecordRetirementFailure(error); detachCompletion.TrySetException(error); throw; }
    }

    private NativeReference FindClass(string className)
    {
        var utf8 = CString(className);
        var actual = ReserveReference();
        var pending = ReserveThrowable();
        actual.Local = functions!.FindClass(environment, utf8.Pointer);
        CheckPending(pending);
        Promote(actual);
        if (actual.Value == IntPtr.Zero) throw new InvalidOperationException("An actual Android JNI class is unavailable.");
        return actual;
    }

    private NativeReference GetObjectClass(IntPtr value)
    {
        var actual = ReserveReference();
        var pending = ReserveThrowable();
        actual.Local = functions!.GetObjectClass(environment, value);
        CheckPending(pending);
        Promote(actual);
        if (actual.Value == IntPtr.Zero) throw new InvalidOperationException("An actual Android JNI class is unavailable.");
        return actual;
    }

    private IntPtr GetMethod(IntPtr actualClass, string methodName, string signature, bool isStatic = false)
    {
        var method = CString(methodName);
        var descriptor = CString(signature);
        var pending = ReserveThrowable();
        var result = isStatic
            ? functions!.GetStaticMethodID(environment, actualClass, method.Pointer, descriptor.Pointer)
            : functions!.GetMethodID(environment, actualClass, method.Pointer, descriptor.Pointer);
        CheckPending(pending);
        if (result == IntPtr.Zero) throw new InvalidOperationException("An actual Android JNI method is unavailable.");
        // IDs are borrowed VM metadata, held valid by the actual class reference.
        return result;
    }

    private NativeReference NewString(string value)
    {
        var characters = ReserveManaged();
        characters.Characters = value.ToCharArray();
        Pin(characters);
        var actual = ReserveReference();
        var pending = ReserveThrowable();
        actual.Local = functions!.NewString(environment, characters.Pointer, value.Length);
        CheckPending(pending);
        Promote(actual);
        if (actual.Value == IntPtr.Zero) throw new InvalidOperationException("An actual Android JNI string is unavailable.");
        return actual;
    }

    private string CopyString(IntPtr actualString, bool boundedDiagnostic = false)
    {
        var pendingLength = ReserveThrowable();
        var length = functions!.GetStringLength(environment, actualString);
        CheckPending(pendingLength);
        if (length < 0) throw new InvalidOperationException("An actual Android JNI string has an invalid extent.");
        if (boundedDiagnostic) length = Math.Min(length, 4096);
        var characters = ReserveManaged();
        characters.Characters = new char[length];
        Pin(characters);
        if (length != 0)
        {
            var pendingCopy = ReserveThrowable();
            functions.GetStringRegion(environment, actualString, 0, length, characters.Pointer);
            CheckPending(pendingCopy);
        }
        return new string(characters.Characters!);
    }

    private NativeReference CallObject(IntPtr target, IntPtr method, bool isByteArray = false,
        Action<NativeReference>? observeActual = null)
    {
        var actual = ReserveReference();
        actual.IsByteArray = isByteArray;
        var pending = ReserveThrowable();
        actual.Local = functions!.CallObjectMethodA(environment, target, method, arguments!.Pointer);
        observeActual?.Invoke(actual);
        CheckPending(pending);
        Promote(actual);
        return actual;
    }

    private NativeReference CallStaticObject(IntPtr actualClass, IntPtr method)
    {
        var actual = ReserveReference();
        var pending = ReserveThrowable();
        actual.Local = functions!.CallStaticObjectMethodA(environment, actualClass, method, arguments!.Pointer);
        CheckPending(pending);
        Promote(actual);
        return actual;
    }

    private NativeReference NewObject(IntPtr actualClass, IntPtr constructor)
    {
        var actual = ReserveReference();
        var pending = ReserveThrowable();
        actual.Local = functions!.NewObjectA(environment, actualClass, constructor, arguments!.Pointer);
        CheckPending(pending);
        Promote(actual);
        if (actual.Value == IntPtr.Zero) throw new InvalidOperationException("An actual Android JNI parameter object is unavailable.");
        return actual;
    }

    private void CallVoid(IntPtr target, IntPtr method)
    {
        var pending = ReserveThrowable();
        functions!.CallVoidMethodA(environment, target, method, arguments!.Pointer);
        CheckPending(pending);
    }

    private NativeReference NewByteArray(ManagedResource source)
    {
        var actual = ReserveReference();
        actual.IsByteArray = true;
        actual.ArrayLength = source.Length;
        actual.ZeroBuffer = AllocateBytes(actual.ArrayLength);
        Pin(actual.ZeroBuffer);
        Pin(source);
        var pendingFactory = ReserveThrowable();
        actual.Local = functions!.NewByteArray(environment, actual.ArrayLength);
        CheckPending(pendingFactory);
        Promote(actual);
        if (actual.Value == IntPtr.Zero) throw new InvalidOperationException("An actual Android JNI byte array is unavailable.");
        if (actual.ArrayLength != 0)
        {
            var pendingCopy = ReserveThrowable();
            functions.SetByteArrayRegion(environment, actual.Value, 0, actual.ArrayLength, source.Pointer);
            CheckPending(pendingCopy);
        }
        return actual;
    }

    private void PrepareArrayZeroing(NativeReference actual)
    {
        var pending = ReserveThrowable();
        actual.ArrayLength = functions!.GetArrayLength(environment, actual.Value);
        CheckPending(pending);
        if (actual.ArrayLength < 0) throw new InvalidOperationException("An actual Android JNI byte array has an invalid extent.");
        actual.ZeroBuffer = AllocateBytes(actual.ArrayLength);
        Pin(actual.ZeroBuffer);
    }

    private ManagedResource CString(string value)
    {
        // These callers supply fixed ASCII class/method/signature metadata.
        var actual = EncodeUtf8(value + '\0');
        Pin(actual);
        return actual;
    }

    private ManagedResource EncodeUtf8(string value)
    {
        var actual = AllocateBytes(Encoding.UTF8.GetByteCount(value));
        Encoding.UTF8.GetBytes(value.AsSpan(), actual.Bytes!.AsSpan());
        return actual;
    }

    private ManagedResource AllocateBytes(int length)
    {
        var actual = ReserveManaged();
        actual.Bytes = new byte[length];
        return actual;
    }

    private void Pin(ManagedResource actual)
    {
        if (actual.Pin.IsAllocated) return;
        actual.Pin = GCHandle.Alloc((object?)actual.Bytes ?? actual.Characters!, GCHandleType.Pinned);
        actual.Pointer = actual.Pin.AddrOfPinnedObject();
    }

    private void SetArguments(IntPtr first = default, IntPtr second = default, IntPtr third = default)
    {
        arguments!.Bytes!.AsSpan().Clear();
        Marshal.WriteIntPtr(arguments.Pointer, 0, first);
        Marshal.WriteIntPtr(arguments.Pointer, 8, second);
        Marshal.WriteIntPtr(arguments.Pointer, 16, third);
    }

    private NativeReference ReserveReference()
    {
        if (closeStarted || referenceCount == references.Length) throw unconfirmed;
        return references[referenceCount++];
    }

    private NativeReference ReserveThrowable()
    {
        if (throwableCount == throwableReferences.Length) throw unconfirmed;
        return throwableReferences[throwableCount++];
    }

    private ManagedResource ReserveManaged()
    {
        if (closeStarted || managedCount == managed.Length) throw unconfirmed;
        return managed[managedCount++];
    }

    private void Promote(NativeReference actual)
    {
        if (actual.Local == IntPtr.Zero) return;
        var pending = ReserveThrowable();
        actual.Global = functions!.NewGlobalRef(environment, actual.Local);
        CheckPending(pending);
        if (actual.Global == IntPtr.Zero)
        {
            RecordRetirementFailure(unconfirmed);
            throw unconfirmed;
        }
        // The global reference is actual strong VM custody before the local
        // transfer cleanup. A failed cleanup retains both and never retries it.
        RetireLocal(actual);
    }

    private void CheckPending(NativeReference pending)
    {
        if (functions!.ExceptionCheck(environment) == 0) return;
        if (diagnosticConversion)
        {
            CaptureThrowable(pending, promote: false);
            RecordRetirementFailure(unconfirmed);
            throw unconfirmed;
        }
        // Store genuine native A before any conversion, secondary call or
        // wrapper allocation. This diagnostic was reserved before SDK work.
        nativeFailure.ActualThrowable = pending;
        firstBodyFailure ??= mappedNativeFailure;
        try
        {
            CaptureThrowable(pending, promote: true);
            diagnosticConversion = true;
            PopulateDiagnostic(pending.Value);
        }
        catch (Exception conversionFailure) { RecordRetirementFailure(conversionFailure); }
        finally { diagnosticConversion = false; }
        throw mappedNativeFailure;
    }

    private void CaptureThrowable(NativeReference actual, bool promote)
    {
        actual.Local = functions!.ExceptionOccurred(environment);
        if (actual.ClearStarted)
        {
            RequireCompleted(actual.ClearCompletion.Task);
        }
        else
        {
            actual.ClearStarted = true;
            try
            {
                functions.ExceptionClear(environment);
                actual.ClearCompletion.TrySetResult(true);
            }
            catch (Exception error)
            {
                uncertainExceptionClear ??= error;
                actual.ClearCompletion.TrySetException(error);
                throw;
            }
        }
        if (actual.Local == IntPtr.Zero)
        {
            RecordRetirementFailure(unconfirmed);
            throw unconfirmed;
        }
        if (!promote) return;
        var secondary = ReserveThrowable();
        actual.Global = functions.NewGlobalRef(environment, actual.Local);
        if (functions.ExceptionCheck(environment) != 0)
        {
            CaptureThrowable(secondary, promote: false);
            RecordRetirementFailure(unconfirmed);
            throw unconfirmed;
        }
        if (actual.Global == IntPtr.Zero)
        {
            RecordRetirementFailure(unconfirmed);
            throw unconfirmed;
        }
        RetireLocal(actual);
    }

    private void PopulateDiagnostic(IntPtr actualThrowable)
    {
        var throwableClass = GetObjectClass(actualThrowable);
        var classClass = FindClass("java/lang/Class");
        var getName = GetMethod(classClass.Value, "getName", "()Ljava/lang/String;");
        SetArguments();
        var typeName = CallObject(throwableClass.Value, getName);
        if (typeName.Value != IntPtr.Zero) nativeFailure.JavaType = CopyString(typeName.Value, boundedDiagnostic: true);
        var messageMethod = GetMethod(throwableClass.Value, "getMessage", "()Ljava/lang/String;");
        SetArguments();
        var message = CallObject(actualThrowable, messageMethod);
        if (message.Value != IntPtr.Zero) nativeFailure.JavaMessage = CopyString(message.Value, boundedDiagnostic: true);
        var causeMethod = GetMethod(throwableClass.Value, "getCause", "()Ljava/lang/Throwable;");
        SetArguments();
        var cause = CallObject(actualThrowable, causeMethod);
        if (cause.Value == IntPtr.Zero) return;
        var causeClass = GetObjectClass(cause.Value);
        var causeMessageMethod = GetMethod(causeClass.Value, "getMessage", "()Ljava/lang/String;");
        SetArguments();
        var causeMessage = CallObject(cause.Value, causeMessageMethod);
        if (causeMessage.Value != IntPtr.Zero) nativeFailure.FirstCauseMessage = CopyString(causeMessage.Value, boundedDiagnostic: true);
    }

    internal void CloseOnProducerThread()
    {
        if (closeStarted)
        {
            RequirePhysicalRetirementCompleted();
            return;
        }
        if (producerThread is not null && !ReferenceEquals(producerThread, Thread.CurrentThread))
            throw new InvalidOperationException("Android JNI resources must retire on their actual producer thread.");
        closeStarted = true;
        try
        {
            // A failed delegate/native call may have left an actual Throwable.
            if (functions is not null && uncertainExceptionClear is null)
            {
                try
                {
                    var pending = ReserveThrowable();
                    if (functions.ExceptionCheck(environment) != 0)
                    {
                        CaptureThrowable(pending, promote: false);
                        RecordRetirementFailure(unconfirmed);
                    }
                }
                catch (Exception error) { RecordRetirementFailure(error); }
            }
            // No new retirement delegates/arrays are allocated after sealing.
            for (var index = referenceCount - 1; index >= 0; index--)
                try { RetireArray(references[index]); }
                catch (Exception error) { RecordRetirementFailure(error); }
            for (var index = referenceCount - 1; index >= 0; index--)
                try { RetireReference(references[index]); }
                catch (Exception error) { RecordRetirementFailure(error); }
            for (var index = throwableCount - 1; index >= 0; index--)
                try { RetireReference(throwableReferences[index]); }
                catch (Exception error) { RecordRetirementFailure(error); }
            // Pins outlive every native copy/zero operation, then bytes/chars.
            for (var index = managedCount - 1; index >= 0; index--)
                try { RetirePin(managed[index]); }
                catch (Exception error) { RecordRetirementFailure(error); }
            for (var index = managedCount - 1; index >= 0; index--)
                try { RetireManaged(managed[index]); }
                catch (Exception error) { RecordRetirementFailure(error); }
            if (firstRetirementFailure is null) physicalCompletion.TrySetResult(true);
            else physicalCompletion.TrySetException(firstRetirementFailure);
        }
        catch (Exception error)
        {
            RecordRetirementFailure(error);
            physicalCompletion.TrySetException(firstRetirementFailure!);
        }
        RequirePhysicalRetirementCompleted();
    }

    internal void RequirePhysicalRetirementCompleted()
    {
        if (!physicalCompletion.Task.IsCompleted) throw unconfirmed;
        // Only a completed inline producer task is joined: never synchronously
        // wait for an asynchronous SDK/UI/root/operation producer.
        physicalCompletion.Task.GetAwaiter().GetResult();
    }

    private void RecordRetirementFailure(Exception error) => firstRetirementFailure ??= error;

    private void RetireArray(NativeReference actual)
    {
        if (!actual.IsByteArray || actual.Value == IntPtr.Zero) return;
        if (actual.ZeroStarted) { RequireCompleted(actual.ZeroCompletion.Task); return; }
        actual.ZeroStarted = true;
        try
        {
            if (actual.ArrayLength < 0 || actual.ZeroBuffer is null || !actual.ZeroBuffer.Pin.IsAllocated)
                throw unconfirmed;
            if (actual.ArrayLength != 0)
            {
                var pending = ReserveThrowable();
                if (uncertainExceptionClear is not null || functions!.ExceptionCheck(environment) != 0) throw unconfirmed;
                functions.SetByteArrayRegion(environment, actual.Value, 0, actual.ArrayLength, actual.ZeroBuffer.Pointer);
                if (functions.ExceptionCheck(environment) != 0)
                {
                    CaptureThrowable(pending, promote: false);
                    throw unconfirmed;
                }
            }
            actual.ZeroCompletion.TrySetResult(true);
        }
        catch (Exception error) { actual.ZeroCompletion.TrySetException(error); throw; }
    }

    private void RetireLocal(NativeReference actual)
    {
        if (actual.LocalStarted) { RequireCompleted(actual.LocalCompletion.Task); return; }
        actual.LocalStarted = true;
        try
        {
            if (actual.Local != IntPtr.Zero) functions!.DeleteLocalRef(environment, actual.Local);
            actual.Local = IntPtr.Zero;
            actual.LocalCompletion.TrySetResult(true);
        }
        catch (Exception error)
        {
            RecordRetirementFailure(error);
            actual.LocalCompletion.TrySetException(error);
            throw;
        }
    }

    private void RetireReference(NativeReference actual)
    {
        if (actual.GlobalStarted) { RequireCompleted(actual.GlobalCompletion.Task); return; }
        actual.GlobalStarted = true;
        try
        {
            if (actual.IsByteArray && actual.Value != IntPtr.Zero)
                RequireCompleted(actual.ZeroCompletion.Task);
            if (actual.ClearStarted) RequireCompleted(actual.ClearCompletion.Task);
            RetireLocal(actual);
            if (actual.Global != IntPtr.Zero) functions!.DeleteGlobalRef(environment, actual.Global);
            actual.Global = IntPtr.Zero;
            actual.GlobalCompletion.TrySetResult(true);
        }
        catch (Exception error) { actual.GlobalCompletion.TrySetException(error); throw; }
    }

    private static void RetirePin(ManagedResource actual)
    {
        if (actual.PinStarted) { RequireCompleted(actual.PinCompletion.Task); return; }
        actual.PinStarted = true;
        try
        {
            if (actual.Pin.IsAllocated)
            {
                var exactPin = actual.Pin;
                exactPin.Free();
                actual.Pin = default;
            }
            actual.Pointer = IntPtr.Zero;
            actual.PinCompletion.TrySetResult(true);
        }
        catch (Exception error) { actual.PinCompletion.TrySetException(error); throw; }
    }

    private static void RetireManaged(ManagedResource actual)
    {
        if (actual.CloseStarted) { RequireCompleted(actual.CloseCompletion.Task); return; }
        actual.CloseStarted = true;
        try
        {
            RequireCompleted(actual.PinCompletion.Task);
            if (actual.Bytes is not null) CryptographicOperations.ZeroMemory(actual.Bytes);
            if (actual.Characters is not null) Array.Clear(actual.Characters);
            actual.Bytes = null;
            actual.Characters = null;
            actual.CloseCompletion.TrySetResult(true);
        }
        catch (Exception error) { actual.CloseCompletion.TrySetException(error); throw; }
    }

    private static void RequireCompleted(Task actualRetirement)
    {
        if (!actualRetirement.IsCompleted)
            throw new InvalidOperationException("The inline Android retirement has not actually completed.");
        actualRetirement.GetAwaiter().GetResult();
    }

    private static TaskCompletionSource<bool> NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static NativeReference[] CreateReferences(int capacity)
    {
        var values = new NativeReference[capacity];
        for (var index = 0; index < values.Length; index++) values[index] = new NativeReference();
        return values;
    }

    private static ManagedResource[] CreateManaged(int capacity)
    {
        var values = new ManagedResource[capacity];
        for (var index = 0; index < values.Length; index++) values[index] = new ManagedResource();
        return values;
    }

    private sealed class NativeReference
    {
        internal IntPtr Local;
        internal IntPtr Global;
        internal IntPtr Value => Global != IntPtr.Zero ? Global : Local;
        internal bool IsByteArray;
        internal int ArrayLength = -1;
        internal ManagedResource? ZeroBuffer;
        internal bool ClearStarted;
        internal readonly TaskCompletionSource<bool> ClearCompletion = NewCompletion();
        internal bool ZeroStarted;
        internal bool LocalStarted;
        internal bool GlobalStarted;
        internal readonly TaskCompletionSource<bool> ZeroCompletion = NewCompletion();
        internal readonly TaskCompletionSource<bool> LocalCompletion = NewCompletion();
        internal readonly TaskCompletionSource<bool> GlobalCompletion = NewCompletion();
    }

    private sealed class ManagedResource
    {
        internal byte[]? Bytes;
        internal int WrittenLength = -1;
        internal int Length => WrittenLength >= 0 ? WrittenLength : Bytes!.Length;
        internal char[]? Characters;
        internal GCHandle Pin;
        internal IntPtr Pointer;
        internal bool PinStarted;
        internal bool CloseStarted;
        internal readonly TaskCompletionSource<bool> PinCompletion = NewCompletion();
        internal readonly TaskCompletionSource<bool> CloseCompletion = NewCompletion();
    }

    // Selected-only managed diagnostic; raw native references stay in their
    // actual owner. It does not recursively construct SDK Throwable peers or
    // a cause/stack graph, and provides no physical-success capability.
    private sealed class NativeFailureDiagnostic : Exception
    {
        internal NativeReference? ActualThrowable;
        internal string? JavaType;
        internal string? JavaMessage;
        internal string? FirstCauseMessage;
        internal NativeFailureDiagnostic() : base("The actual Android Java creation reported a native exception.") { }
        public override string Message => JavaMessage ?? base.Message;
    }

    private sealed class NativeFunctions
    {
        internal readonly FindClassDelegate FindClass;
        internal readonly ReferenceDelegate GetObjectClass;
        internal readonly MethodDelegate GetMethodID;
        internal readonly MethodDelegate GetStaticMethodID;
        internal readonly ObjectCallDelegate CallObjectMethodA;
        internal readonly ObjectCallDelegate CallStaticObjectMethodA;
        internal readonly ObjectCallDelegate NewObjectA;
        internal readonly VoidCallDelegate CallVoidMethodA;
        internal readonly BooleanCallDelegate CallBooleanMethodA;
        internal readonly IntCallDelegate CallIntMethodA;
        internal readonly NewObjectArrayDelegate NewObjectArray;
        internal readonly SetObjectArrayElementDelegate SetObjectArrayElement;
        internal readonly NewStringDelegate NewString;
        internal readonly LengthDelegate GetStringLength;
        internal readonly RegionDelegate GetStringRegion;
        internal readonly LengthDelegate GetArrayLength;
        internal readonly NewArrayDelegate NewByteArray;
        internal readonly RegionDelegate GetByteArrayRegion;
        internal readonly RegionDelegate SetByteArrayRegion;
        internal readonly CheckDelegate ExceptionCheck;
        internal readonly EnvironmentReferenceDelegate ExceptionOccurred;
        internal readonly EnvironmentVoidDelegate ExceptionClear;
        internal readonly ReferenceDelegate NewGlobalRef;
        internal readonly ReferenceVoidDelegate DeleteLocalRef;
        internal readonly ReferenceVoidDelegate DeleteGlobalRef;

        internal NativeFunctions(IntPtr actualEnvironment)
        {
            var table = Marshal.ReadIntPtr(actualEnvironment);
            FindClass = Load<FindClassDelegate>(table, 6);
            ExceptionOccurred = Load<EnvironmentReferenceDelegate>(table, 15);
            ExceptionClear = Load<EnvironmentVoidDelegate>(table, 17);
            NewGlobalRef = Load<ReferenceDelegate>(table, 21);
            DeleteGlobalRef = Load<ReferenceVoidDelegate>(table, 22);
            DeleteLocalRef = Load<ReferenceVoidDelegate>(table, 23);
            NewObjectA = Load<ObjectCallDelegate>(table, 30);
            GetObjectClass = Load<ReferenceDelegate>(table, 31);
            GetMethodID = Load<MethodDelegate>(table, 33);
            CallObjectMethodA = Load<ObjectCallDelegate>(table, 36);
            CallBooleanMethodA = Load<BooleanCallDelegate>(table, 39);
            CallIntMethodA = Load<IntCallDelegate>(table, 51);
            NewObjectArray = Load<NewObjectArrayDelegate>(table, 172);
            SetObjectArrayElement = Load<SetObjectArrayElementDelegate>(table, 174);
            CallVoidMethodA = Load<VoidCallDelegate>(table, 63);
            GetStaticMethodID = Load<MethodDelegate>(table, 113);
            CallStaticObjectMethodA = Load<ObjectCallDelegate>(table, 116);
            NewString = Load<NewStringDelegate>(table, 163);
            GetStringLength = Load<LengthDelegate>(table, 164);
            GetArrayLength = Load<LengthDelegate>(table, 171);
            NewByteArray = Load<NewArrayDelegate>(table, 176);
            GetByteArrayRegion = Load<RegionDelegate>(table, 200);
            SetByteArrayRegion = Load<RegionDelegate>(table, 208);
            GetStringRegion = Load<RegionDelegate>(table, 220);
            ExceptionCheck = Load<CheckDelegate>(table, 228);
        }

        private static T Load<T>(IntPtr table, int index) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, checked(index * IntPtr.Size)));
    }

    private sealed class VmFunctions
    {
        internal readonly GetEnvironmentDelegate GetEnv;
        internal readonly AttachDelegate AttachCurrentThread;
        internal readonly DetachDelegate DetachCurrentThread;
        internal VmFunctions(IntPtr actualVm)
        {
            var table = Marshal.ReadIntPtr(actualVm);
            AttachCurrentThread = Load<AttachDelegate>(table, 4);
            DetachCurrentThread = Load<DetachDelegate>(table, 5);
            GetEnv = Load<GetEnvironmentDelegate>(table, 6);
        }
        private static T Load<T>(IntPtr table, int index) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, checked(index * IntPtr.Size)));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetEnvironmentDelegate(IntPtr vm, out IntPtr env, int version);
    [StructLayout(LayoutKind.Sequential)]
    private struct VmAttachArguments
    {
        internal int Version;
        internal IntPtr Name;
        internal IntPtr Group;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AttachDelegate(IntPtr vm, out IntPtr env, ref VmAttachArguments arguments);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DetachDelegate(IntPtr vm);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte BooleanCallDelegate(IntPtr env, IntPtr target, IntPtr method, IntPtr args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int IntCallDelegate(IntPtr env, IntPtr target, IntPtr method, IntPtr args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr NewObjectArrayDelegate(IntPtr env, int count, IntPtr type, IntPtr initial);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetObjectArrayElementDelegate(IntPtr env, IntPtr array, int index, IntPtr value);

    // Fixed JNI C ABI: jobject/jclass/jmethodID/pointers are IntPtr, jint/jsize
    // are signed 32-bit, jboolean is unsigned byte, jchar is UTF-16. The A
    // variants receive a pinned jvalue[3], never a platform va_list.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr FindClassDelegate(IntPtr env, IntPtr name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ReferenceDelegate(IntPtr env, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ReferenceVoidDelegate(IntPtr env, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr MethodDelegate(IntPtr env, IntPtr type, IntPtr name, IntPtr signature);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ObjectCallDelegate(IntPtr env, IntPtr value, IntPtr method, IntPtr args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void VoidCallDelegate(IntPtr env, IntPtr value, IntPtr method, IntPtr args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr NewStringDelegate(IntPtr env, IntPtr characters, int length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int LengthDelegate(IntPtr env, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr NewArrayDelegate(IntPtr env, int length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RegionDelegate(IntPtr env, IntPtr value, int start, int length, IntPtr buffer);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte CheckDelegate(IntPtr env);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr EnvironmentReferenceDelegate(IntPtr env);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void EnvironmentVoidDelegate(IntPtr env);
}
