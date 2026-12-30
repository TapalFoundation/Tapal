using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Java.Interop;
using Tapal.Platform;
using Innvt.Framework.Abstractions.Security;

namespace Tapal.Platform.Android;

// Only the sealed store's privately registered existing-read producer uses this
// owner. It never creates a master key or wraps a returned Java object in a
// managed peer. A witnessed conditional removal uses this same JNI producer. All JNI work is inline
// on the one attached producer thread. The runtime and preferences are borrowed.
internal sealed class AndroidSelectedSecretReadJni
{
    private const string ReadFailure = "Android Keystore could not read the requested Tapal secret.";
    private readonly ISharedPreferences preferences;
    private readonly string name;
    private readonly string alias;
    private readonly string version;
    private readonly Func<Exception, Exception>? classifyUncertainRemoval;
    private readonly NativeReference[] references = CreateReferences(64);
    private readonly NativeReference[] throwableReferences = CreateReferences(128);
    private readonly ManagedResource[] managed = CreateManaged(256);
    private readonly TaskCompletionSource<bool> physicalCompletion = NewCompletion();
    private readonly NativeFailureDiagnostic nativeFailure = new();
    private readonly InvalidOperationException mappedNativeFailure;
    private readonly FormatException base64FormatFailure = CreateBase64FormatFailure();
    private string? actualProducedValue;
    private PlatformSecretReadOperation? actualOperation;
    private readonly InvalidOperationException unconfirmed = new("The actual Android JNI retirement is unconfirmed.");
    private Thread? producerThread;
    private IntPtr environment;
    private NativeFunctions? functions;
    private ManagedResource? arguments;
    private int referenceCount;
    private int throwableCount;
    private int managedCount;
    private bool readStarted;
    private bool closeStarted;
    private bool diagnosticConversion;
    private Exception? firstBodyFailure;
    private Exception? firstRetirementFailure;
    private Exception? uncertainExceptionClear;

    internal AndroidSelectedSecretReadJni(ISharedPreferences preferences, string name, string alias, string version,
        Func<Exception, Exception>? classifyUncertainRemoval = null)
    {
        this.preferences = preferences;
        this.name = name;
        this.alias = alias;
        this.version = version;
        this.classifyUncertainRemoval = classifyUncertainRemoval;
        // Allocated before the SDK producer: a native A cannot be lost because
        // a managed Throwable wrapper/message/cause allocation fails afterward.
        mappedNativeFailure = new InvalidOperationException(ReadFailure, nativeFailure);
    }

    internal string? Read(PlatformSecretReadOperation? operation = null, CancellationToken cancellationToken = default)
    {
        if (readStarted || closeStarted) throw new InvalidOperationException("The actual Android JNI read is already admitted.");
        actualOperation = operation;
        readStarted = true;
        producerThread = Thread.CurrentThread;
        try
        {
            environment = JniEnvironment.EnvironmentPointer;
            if (environment == IntPtr.Zero) throw new InvalidOperationException("Android's actual JNI environment is unavailable.");
            functions = new NativeFunctions(environment, operation is { HasConditionalRemoval: true });
            arguments = AllocateBytes(32); // Four JNI jvalue unions, eight bytes on each supported ABI.
            Pin(arguments);

            var nameBytes = EncodeUtf8(name);
            var digest = AllocateBytes(32);
            SHA256.HashData(nameBytes.Bytes!, digest.Bytes!);
            actualOperation?.ReserveMutableControls(256, 4);
            var storageKey = Convert.ToHexString(digest.Bytes!);
            var preferencesHandle = ((IJavaPeerable)preferences).PeerReference.Handle;
            if (preferencesHandle == IntPtr.Zero) throw new InvalidOperationException("Android's actual preference peer is unavailable.");
            var preferenceClass = GetObjectClass(preferencesHandle);
            var getString = GetMethod(preferenceClass.Value, "getString", "(Ljava/lang/String;Ljava/lang/String;)Ljava/lang/String;");
            var keyText = NewString(storageKey);
            SetArguments(keyText.Value, IntPtr.Zero);
            var payloadReference = CallObject(preferencesHandle, getString);
            if (payloadReference.Value == IntPtr.Zero)
            {
                if (operation is { HasConditionalRemoval: true })
                {
                    operation.RequireConditionalRemovalCurrent(cancellationToken);
                    operation.RecordConditionalRemovalResult(SecureStorageRemovalResult.Missing);
                }
                return null;
            }
            var payloadCharacters = CopyStringCharacters(payloadReference.Value);
            var payload = payloadCharacters.Characters.AsSpan();
            if (operation is { HasConditionalRemoval: true } && !operation.MatchesOriginalEncodedEntry(payload))
            {
                operation.RequireConditionalRemovalCurrent(cancellationToken);
                operation.RecordConditionalRemovalResult(SecureStorageRemovalResult.Changed);
                return null; // A recreated equal plaintext still has a different native envelope.
            }
            var firstSeparator = payload.IndexOf(':');
            var secondRelative = firstSeparator < 0 ? -1 : payload[(firstSeparator + 1)..].IndexOf(':');
            var secondSeparator = secondRelative < 0 ? -1 : checked(firstSeparator + 1 + secondRelative);
            if (firstSeparator < 0 || secondSeparator < 0 || payload[(secondSeparator + 1)..].IndexOf(':') >= 0 ||
                !payload[..firstSeparator].SequenceEqual(version.AsSpan()))
                throw new InvalidOperationException("Android secure storage found an unsupported secret record.");

            ManagedResource iv;
            ManagedResource ciphertext;
            try
            {
                iv = DecodeBase64(payload[(firstSeparator + 1)..secondSeparator]);
                ciphertext = DecodeBase64(payload[(secondSeparator + 1)..]);
            }
            catch (FormatException error)
            {
                throw new InvalidOperationException("Android secure storage found a damaged secret record.", error);
            }
            if (iv.Length is < 12 or > 16 || ciphertext.Length < 16)
                throw new InvalidOperationException("Android secure storage found a damaged secret record.");
            var aad = EncodeUtf8(storageKey);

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
                throw new InvalidOperationException("Android secure storage's master key is unavailable. Existing secret records were preserved.");

            var cipherClass = FindClass("javax/crypto/Cipher");
            var getCipher = GetMethod(cipherClass.Value, "getInstance", "(Ljava/lang/String;)Ljavax/crypto/Cipher;", isStatic: true);
            var cipherName = NewString("AES/GCM/NoPadding");
            SetArguments(cipherName.Value);
            var cipher = CallStaticObject(cipherClass.Value, getCipher);
            if (cipher.Value == IntPtr.Zero) throw new InvalidOperationException("Android Keystore AES-GCM is unavailable.");
            var ivArray = NewByteArray(iv);
            var parametersClass = FindClass("javax/crypto/spec/GCMParameterSpec");
            var constructor = GetMethod(parametersClass.Value, "<init>", "(I[B)V");
            SetArguments(IntPtr.Zero, ivArray.Value);
            Marshal.WriteInt32(arguments!.Pointer, 0, 128);
            var parameters = NewObject(parametersClass.Value, constructor);
            var init = GetMethod(cipherClass.Value, "init", "(ILjava/security/Key;Ljava/security/spec/AlgorithmParameterSpec;)V");
            SetArguments(IntPtr.Zero, key.Value, parameters.Value);
            Marshal.WriteInt32(arguments.Pointer, 0, 2); // Cipher.DECRYPT_MODE, the original selected mode.
            CallVoid(cipher.Value, init);
            var aadArray = NewByteArray(aad);
            var updateAad = GetMethod(cipherClass.Value, "updateAAD", "([B)V");
            SetArguments(aadArray.Value);
            CallVoid(cipher.Value, updateAad);
            var cipherArray = NewByteArray(ciphertext);
            if (actualOperation is { HasMutableCompletion: true })
            {
                // Real initialized Cipher supplies the actual caller-output capacity.
                // Its provider internals remain a supported dependency, not Tapal's
                // universal heap bound. Every explicit Java/managed copy is charged.
                var getOutputSize = GetMethod(cipherClass.Value, "getOutputSize", "(I)I");
                SetArguments(); Marshal.WriteInt32(arguments.Pointer, 0, ciphertext.Length);
                var capacity = CallInt(cipher.Value, getOutputSize);
                if (capacity < 0) throw new InvalidOperationException("Android Keystore returned an invalid output capacity.");
                var copiedOutput = AllocateBytes(capacity);
                var output = NewByteArray(copiedOutput); // Exact preowned zero/copy/pin rosters.
                var doFinalInto = GetMethod(cipherClass.Value, "doFinal", "([BII[B)I");
                SetArguments(cipherArray.Value, IntPtr.Zero, IntPtr.Zero);
                Marshal.WriteInt32(arguments.Pointer, 16, ciphertext.Length);
                Marshal.WriteIntPtr(arguments.Pointer, 24, output.Value);
                var written = CallInt(cipher.Value, doFinalInto);
                if (written < 0 || written > capacity)
                    throw new InvalidOperationException("Android Keystore returned an invalid output extent.");
                if (written != 0)
                {
                    var pending = ReserveThrowable();
                    functions.GetByteArrayRegion(environment, output.Value, 0, written, copiedOutput.Pointer);
                    CheckPending(pending);
                }
                return actualOperation.CompleteDecodedSecret(Encoding.UTF8, copiedOutput.Bytes.AsSpan(0, written));
            }
            var doFinal = GetMethod(cipherClass.Value, "doFinal", "([B)[B");
            SetArguments(cipherArray.Value);
            var plaintext = CallObject(cipher.Value, doFinal, isByteArray: true);
            if (plaintext.Value == IntPtr.Zero)
                throw new InvalidOperationException("Android Keystore did not decrypt the requested secret.");
            PrepareArrayZeroing(plaintext);
            var copied = AllocateBytes(plaintext.ArrayLength);
            Pin(copied);
            if (copied.Bytes!.Length != 0)
            {
                var pending = ReserveThrowable();
                functions.GetByteArrayRegion(environment, plaintext.Value, 0, copied.Bytes.Length, copied.Pointer);
                CheckPending(pending);
            }
            // Preserve ordinary permissive UTF-8 decoding and the exact value.
            // No native/helper cleanup occurs between this result and its caller.
            actualProducedValue = Encoding.UTF8.GetString(copied.Bytes!);
            if (operation is { HasConditionalRemoval: true })
            {
                operation.RequireConditionalRemovalCurrent(cancellationToken);
                if (!operation.MatchesExpectedRemovalValue(actualProducedValue))
                {
                    operation.RecordConditionalRemovalResult(SecureStorageRemovalResult.Changed);
                    return null;
                }
                RemoveObservedEntry(operation, preferencesHandle, preferenceClass.Value, keyText.Value, cancellationToken);
                return null;
            }
            if (operation is { CanObserveConditionalRemoval: true }) operation.ObserveConditionalRemovalEntry(payload);
            return actualProducedValue;
        }
        catch (InvalidOperationException error)
        {
            firstBodyFailure ??= error;
            throw;
        }
        catch (Exception error)
        {
            firstBodyFailure ??= error;
            InvalidOperationException mapped;
            try { mapped = new InvalidOperationException(ReadFailure, error); }
            catch (Exception allocationFailure)
            {
                RecordRetirementFailure(allocationFailure);
                ExceptionDispatchInfo.Capture(error).Throw();
                throw;
            }
            throw mapped;
        }
    }

    private void RemoveObservedEntry(PlatformSecretReadOperation operation, IntPtr preferencesHandle,
        IntPtr preferenceClass, IntPtr keyText, CancellationToken cancellationToken)
    {
        var classify = classifyUncertainRemoval ?? throw new PlatformNotSupportedException(
            "This JNI owner has no qualified conditional mutation classifier.");
        // Preparation precedes the mutation uncertainty boundary. Every returned
        // editor/class/reference uses the original group's actual native custody.
        var edit = GetMethod(preferenceClass, "edit", "()Landroid/content/SharedPreferences$Editor;");
        SetArguments();
        var editor = CallObject(preferencesHandle, edit);
        if (editor.Value == IntPtr.Zero) throw new InvalidOperationException("Android secure storage could not begin a private update.");
        var editorClass = GetObjectClass(editor.Value);
        var remove = GetMethod(editorClass.Value, "remove", "(Ljava/lang/String;)Landroid/content/SharedPreferences$Editor;");
        var commit = GetMethod(editorClass.Value, "commit", "()Z");
        operation.RequireConditionalRemovalCurrent(cancellationToken);
        SetArguments(keyText);
        try
        {
            _ = CallObject(editor.Value, remove);
            SetArguments();
            var pending = ReserveThrowable();
            var committed = functions!.CallBooleanMethodA!(environment, editor.Value, commit, arguments!.Pointer) != 0;
            CheckPending(pending); // A native exception cannot be certified by its undefined primitive return.
            if (!committed) throw new InvalidOperationException("Android secure storage did not delete the observed secret.");
            operation.RecordConditionalRemovalResult(SecureStorageRemovalResult.Removed);
        }
        catch (Exception error) { throw classify(error); }
        // No cancellation/current callback after Commit: retain its actual ACK,
        // then the original JNI finally and Gate settlement own physical cleanup.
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
        actualOperation?.ReserveMutableCharacterDestination(value.Length);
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
        var characters = CopyStringCharacters(actualString, boundedDiagnostic);
        actualOperation?.ReserveMutableControls(checked(64L + 2L * characters.Characters!.Length), 1);
        return new string(characters.Characters);
    }

    private ManagedResource CopyStringCharacters(IntPtr actualString, bool boundedDiagnostic = false)
    {
        var pendingLength = ReserveThrowable();
        var length = functions!.GetStringLength(environment, actualString);
        CheckPending(pendingLength);
        if (length < 0) throw new InvalidOperationException("An actual Android JNI string has an invalid extent.");
        if (boundedDiagnostic) length = Math.Min(length, 4096);
        var characters = ReserveManaged();
        actualOperation?.ReserveMutableCharacterDestination(length);
        characters.Characters = new char[length];
        Pin(characters);
        if (length != 0)
        {
            var pendingCopy = ReserveThrowable();
            functions.GetStringRegion(environment, actualString, 0, length, characters.Pointer);
            CheckPending(pendingCopy);
        }
        return characters;
    }

    private NativeReference CallObject(IntPtr target, IntPtr method, bool isByteArray = false)
    {
        var actual = ReserveReference();
        actual.IsByteArray = isByteArray;
        var pending = ReserveThrowable();
        actual.Local = functions!.CallObjectMethodA(environment, target, method, arguments!.Pointer);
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

    private int CallInt(IntPtr target, IntPtr method)
    {
        var pending = ReserveThrowable();
        var value = functions!.CallIntMethodA(environment, target, method, arguments!.Pointer);
        CheckPending(pending); return value;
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
        actualOperation?.ReserveMutableByteDestination(actual.ArrayLength); // Explicit VM byte payload before factory.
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
        actualOperation?.ReserveMutableControls(checked(64L + 2L * (value.Length + 1L)), 1);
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

    private ManagedResource DecodeBase64(ReadOnlySpan<char> value)
    {
        // The original framework parser still determines accepted characters,
        // padding and whitespace. Its destination is actual caller-owned memory
        // even when it reports malformed input after partially writing bytes.
        var nonWhitespace = 0;
        foreach (var character in value)
            if (character is not (' ' or '\t' or '\r' or '\n')) nonWhitespace++;
        var actual = AllocateBytes(checked((nonWhitespace / 4) * 3 + 3));
        if (!Convert.TryFromBase64Chars(value, actual.Bytes!.AsSpan(), out var length))
            throw base64FormatFailure;
        actual.WrittenLength = length;
        return actual;
    }

    private static FormatException CreateBase64FormatFailure()
    {
        // Memory-only reservation obtains this framework's same localized
        // FormatException before native work. The fixed invalid one-character
        // literal cannot produce a nonempty sensitive decoded array.
        try { _ = Convert.FromBase64String("!"); }
        catch (FormatException actual) { return actual; }
        throw new InvalidOperationException("The framework Base64 diagnostic was not produced.");
    }

    private ManagedResource AllocateBytes(int length)
    {
        var actual = ReserveManaged();
        actualOperation?.ReserveMutableByteDestination(length);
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
            if (actual.Pin.IsAllocated) actual.Pin.Free();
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
        internal NativeFailureDiagnostic() : base("The actual Android Java read reported a native exception.") { }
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
        internal readonly IntCallDelegate CallIntMethodA;
        internal readonly BooleanCallDelegate? CallBooleanMethodA;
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

        internal NativeFunctions(IntPtr actualEnvironment, bool conditionalRemoval)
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
            if (conditionalRemoval) CallBooleanMethodA = Load<BooleanCallDelegate>(table, 39);
            CallVoidMethodA = Load<VoidCallDelegate>(table, 63);
            CallIntMethodA = Load<IntCallDelegate>(table, 51);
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

    // Fixed JNI C ABI: jobject/jclass/jmethodID/pointers are IntPtr, jint/jsize
    // are signed 32-bit, jboolean is unsigned byte, jchar is UTF-16. The A
    // variants receive a pinned jvalue[4], never a platform va_list.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr FindClassDelegate(IntPtr env, IntPtr name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ReferenceDelegate(IntPtr env, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ReferenceVoidDelegate(IntPtr env, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr MethodDelegate(IntPtr env, IntPtr type, IntPtr name, IntPtr signature);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ObjectCallDelegate(IntPtr env, IntPtr value, IntPtr method, IntPtr args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int IntCallDelegate(IntPtr env, IntPtr value, IntPtr method, IntPtr args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte BooleanCallDelegate(IntPtr env, IntPtr value, IntPtr method, IntPtr args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void VoidCallDelegate(IntPtr env, IntPtr value, IntPtr method, IntPtr args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr NewStringDelegate(IntPtr env, IntPtr characters, int length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int LengthDelegate(IntPtr env, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr NewArrayDelegate(IntPtr env, int length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RegionDelegate(IntPtr env, IntPtr value, int start, int length, IntPtr buffer);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte CheckDelegate(IntPtr env);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr EnvironmentReferenceDelegate(IntPtr env);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void EnvironmentVoidDelegate(IntPtr env);
}
