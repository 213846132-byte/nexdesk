using System;
using System.Collections.Generic;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class InputInjectorPartialSendTests
{
    private static List<Win32Input> CopyBatch(ReadOnlySpan<Win32Input> inputs)
    {
        var copy = new List<Win32Input>(inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
            copy.Add(inputs[i]);
        return copy;
    }

    private static bool HasKeyUp(List<Win32Input> batch, ushort scanCode)
    {
        foreach (Win32Input input in batch)
        {
            if (input.type == Win32InputConstants.InputKeyboard &&
                input.u.ki.wScan == scanCode &&
                (input.u.ki.dwFlags & Win32InputConstants.KeyEventKeyUp) != 0)
                return true;
        }
        return false;
    }

    private static bool HasLeftButtonUp(List<Win32Input> batch)
    {
        foreach (Win32Input input in batch)
        {
            if (input.type == Win32InputConstants.InputMouse &&
                (input.u.mi.dwFlags & Win32InputConstants.MouseEventLeftUp) != 0)
                return true;
        }
        return false;
    }

    [Fact]
    public void PartialSendInput_TriggersImmediateReleaseFallback_ClearsHeldState_AndCountsPartialFailure()
    {
        var batches = new List<List<Win32Input>>();
        int call = 0;
        uint Send(ReadOnlySpan<Win32Input> inputs, out int lastError)
        {
            lastError = 0;
            batches.Add(CopyBatch(inputs));
            call++;
            if (call == 2)
            {
                lastError = 5; // ERROR_ACCESS_DENIED
                return (uint)(inputs.Length - 1); // 0 < sent < written
            }
            return (uint)inputs.Length;
        }

        using var injector = new Win32SendInputInjector(Send);

        // Previously held key tracked by the injector must also be part of the safe fallback.
        Assert.True(injector.Inject(new[] { InputEvent.Key(0x1E, false, down: true) }));
        Assert.Equal(1, injector.HeldInputCount);
        Assert.Equal(1, injector.EventsInjected);

        // Two native inputs built; the fake OS accepts only the first (partial success).
        bool ok = injector.Inject(new[]
        {
            InputEvent.Key(0x20, false, down: true),
            InputEvent.MouseButton(MouseButton.Left, down: true),
        });

        Assert.False(ok);
        Assert.Equal(0, injector.HeldInputCount);
        Assert.Equal(1, injector.SendFailures);
        Assert.Equal(1, injector.PartialSendFailures);
        Assert.Equal(3, injector.SendInputCalls); // initial full + partial + fallback release
        Assert.Equal(1, injector.EventsInjected); // partial batch was not counted as injected
        Assert.Equal(3, batches.Count);

        // Fallback must release the previously tracked key, the batch's key, and the mouse button.
        Assert.Equal(2, batches[1].Count);
        List<Win32Input> fallback = batches[2];
        Assert.Equal(3, fallback.Count);
        Assert.True(HasKeyUp(fallback, 0x1E), "Fallback release missing previously held key 0x1E.");
        Assert.True(HasKeyUp(fallback, 0x20), "Fallback release missing batch key 0x20.");
        Assert.True(HasLeftButtonUp(fallback), "Fallback release missing Left button up.");
    }

    [Fact]
    public void ZeroSentBatch_DoesNotCommitHeldState_AndKeepsPreviousTracking()
    {
        int mode = 0; // 0 = accept all, 1 = reject whole batch, 2 = accept all
        uint Send(ReadOnlySpan<Win32Input> inputs, out int lastError)
        {
            lastError = 0;
            if (mode == 1)
            {
                lastError = 5;
                return 0;
            }
            return (uint)inputs.Length;
        }

        using var injector = new Win32SendInputInjector(Send);
        Assert.True(injector.Inject(new[] { InputEvent.Key(1, false, down: true), InputEvent.Key(2, false, down: true) }));
        Assert.Equal(2, injector.HeldInputCount);
        Assert.Equal(2, injector.EventsInjected);

        mode = 1;
        Assert.False(injector.Inject(new[] { InputEvent.Key(1, false, down: false), InputEvent.Key(2, false, down: false) }));
        Assert.Equal(2, injector.HeldInputCount); // previous tracked state unchanged
        Assert.Equal(2, injector.EventsInjected);
        Assert.Equal(1, injector.SendFailures);
        Assert.Equal(0, injector.PartialSendFailures);

        mode = 2;
        injector.ReleaseAll();
        Assert.Equal(0, injector.HeldInputCount);
    }

    [Fact]
    public void PartialSendInput_SameBatchDownAndUp_StillReleasesPressedKeyAndMouseButton()
    {
        var batches = new List<List<Win32Input>>();
        int call = 0;
        uint Send(ReadOnlySpan<Win32Input> inputs, out int lastError)
        {
            lastError = 0;
            batches.Add(CopyBatch(inputs));
            call++;
            if (call == 1)
            {
                // OS accepts only the first input (Key Down) and rejects the following Up/Click inputs.
                lastError = 5;
                return 1;
            }
            return (uint)inputs.Length;
        }

        using var injector = new Win32SendInputInjector(Send);
        bool ok = injector.Inject(new[]
        {
            InputEvent.Key(0x1E, false, down: true),
            InputEvent.Key(0x1E, false, down: false),
            InputEvent.MouseButton(MouseButton.Left, down: true),
            InputEvent.MouseButton(MouseButton.Left, down: false),
        });

        Assert.False(ok);
        Assert.Equal(0, injector.HeldInputCount);
        Assert.Equal(1, injector.PartialSendFailures);
        Assert.Equal(2, batches.Count);
        Assert.True(HasKeyUp(batches[1], 0x1E), "Fallback release missing same-batch key 0x1E.");
        Assert.True(HasLeftButtonUp(batches[1]), "Fallback release missing same-batch Left mouse button.");
    }
}
