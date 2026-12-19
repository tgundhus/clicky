//! One plain line written into one empty text field of the foreground window:
//! the field that has keyboard focus, or the only visible field with a given name.
//! Never replaces existing text, never writes into a password field, never submits.
//! On request it adds to the end of a plain one-line edit box that already has text; a rich editor keeps its draft.
use crate::{Failure, Target, button, now, teams};
use std::{thread, time::Duration};
use windows::Win32::{Foundation::E_FAIL, UI::Accessibility::*};
use windows::core::{BSTR, Result as ComResult};

fn valid_label(label: &str) -> bool {
    label.is_empty() || label.encode_utf16().count() <= 80 && teams::plain_body(label)
}

fn text_field(kind: UIA_CONTROLTYPE_ID) -> bool {
    kind == UIA_EditControlTypeId
        || kind == UIA_ComboBoxControlTypeId
        || kind == UIA_DocumentControlTypeId
}

// Web editors expose one structural line break in an otherwise empty field.
fn empty(value: &str) -> bool {
    matches!(value, "" | "\n" | "\r" | "\r\n")
}

fn joined(before: &str, added: &str) -> String {
    if before.ends_with(' ') {
        format!("{before}{added}")
    } else {
        format!("{before} {added}")
    }
}

fn written(value: &str, expected: &str) -> bool {
    value.strip_prefix(expected).is_some_and(empty)
}

fn resolve(
    client: &IUIAutomation2,
    target: &Target,
    label: &str,
) -> ComResult<(IUIAutomationElement, IUIAutomationValuePattern)> {
    // SAFETY: The caller has checked the foreground HWND. Every element comes from this
    // client on this thread, and the Value pattern ID matches the requested interface.
    unsafe {
        let root = client.ElementFromHandle(target.hwnd())?;
        let field = if label.is_empty() {
            let focused = client.GetFocusedElement()?;
            // Keyboard focus must be inside the checked window, however deep the page is.
            let walker = client.RawViewWalker()?;
            let mut current = focused.clone();
            let mut inside = false;
            for _ in 0..128 {
                if client.CompareElements(&current, &root)?.as_bool() {
                    inside = true;
                    break;
                }
                current = walker.GetParentElement(&current)?;
            }
            if !inside {
                return Err(E_FAIL.into());
            }
            focused
        } else {
            let role = |id: UIA_CONTROLTYPE_ID| {
                client.CreatePropertyCondition(UIA_ControlTypePropertyId, &id.0.into())
            };
            let condition = client.CreateAndConditionFromNativeArray(&[
                Some(client.CreateOrConditionFromNativeArray(&[
                    Some(role(UIA_EditControlTypeId)?),
                    Some(role(UIA_ComboBoxControlTypeId)?),
                    Some(role(UIA_DocumentControlTypeId)?),
                ])?),
                Some(client.CreatePropertyCondition(UIA_IsOffscreenPropertyId, &false.into())?),
                Some(client.CreatePropertyConditionEx(
                    UIA_NamePropertyId,
                    &label.into(),
                    PropertyConditionFlags_IgnoreCase,
                )?),
            ])?;
            let matches = root.FindAll(TreeScope_Descendants, &condition)?;
            if matches.Length()? != 1 {
                return Err(E_FAIL.into());
            }
            matches.GetElement(0)?
        };
        if !text_field(field.CurrentControlType()?)
            || !field.CurrentIsEnabled()?.as_bool()
            || field.CurrentIsOffscreen()?.as_bool()
            || field.CurrentIsPassword()?.as_bool()
        {
            return Err(E_FAIL.into());
        }
        let value = field.GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)?;
        if value.CurrentIsReadOnly()?.as_bool() {
            return Err(E_FAIL.into());
        }
        Ok((field, value))
    }
}

pub(crate) fn write(target: &Target, label: &str, text: &str, append: bool) -> Result<(), Failure> {
    if !valid_label(label) || text.is_empty() || !teams::plain_body(text) {
        return Err(Failure::Denied);
    }
    target.check()?;
    let client = button::automation_client().map_err(|_| Failure::Failed)?;
    // A browser builds its accessibility tree on the first request, so look more than once.
    let found = now() + 1500;
    let (field, value) = loop {
        match resolve(&client, target, label) {
            Ok(resolved) => break resolved,
            Err(_) if now() < found => {
                target.check()?;
                thread::sleep(Duration::from_millis(100));
            }
            Err(_) => return Err(Failure::Changed),
        }
    };
    // SAFETY: The pattern belongs to the field resolved above on this thread.
    let read = || unsafe { value.CurrentValue() }.map(|current| current.to_string());
    let before = read().map_err(|_| Failure::Changed)?;
    let mut text = text.to_string();
    if !empty(&before) {
        // Setting the value of a rich editor would flatten what is already in it, so only a plain edit box is added to.
        // SAFETY: The field was resolved on this thread.
        let plain = unsafe { field.CurrentControlType() }.is_ok_and(|kind| kind == UIA_EditControlTypeId);
        if !append || !plain || before.contains(['\n', '\r']) || before.encode_utf16().count() > 2000 {
            return Err(Failure::NoteOccupied);
        }
        text = joined(&before, &text);
    }
    let text = text.as_str();
    target.check()?;
    // SAFETY: Focus and the write are scoped to the verified, empty, non-password field.
    // A failure from here on can mean that the text was already written.
    unsafe {
        if !label.is_empty() {
            let _ = field.SetFocus();
        }
        value
            .SetValue(&BSTR::from(text))
            .map_err(|_| Failure::NoteUnverified)?;
    }
    let deadline = now() + 1200;
    loop {
        if read().is_ok_and(|current| written(&current, text)) {
            return target.check().map_err(|_| Failure::NoteUnverified);
        }
        if now() >= deadline {
            return Err(Failure::NoteUnverified);
        }
        thread::sleep(Duration::from_millis(40));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_plain_text_and_plain_field_names() {
        assert!(valid_label(""));
        assert!(valid_label("Search"));
        assert!(!valid_label(" Search"));
        assert!(!valid_label("Search\n"));
        assert!(!valid_label(&"a".repeat(81)));
        let target = Target {
            window: 0,
            pid: 0,
            expires: 0,
        };
        for text in ["", " padded", "two\nlines", "/command", "\u{202e}abc"] {
            assert_eq!(write(&target, "", text, false), Err(Failure::Denied));
            assert_eq!(write(&target, "", text, true), Err(Failure::Denied));
        }
        assert_eq!(joined("Dear Kari,", "thank you"), "Dear Kari, thank you");
        assert_eq!(joined("Dear Kari, ", "thank you"), "Dear Kari, thank you");
        // Valid text still needs a live foreground window.
        assert_ne!(write(&target, "", "hello", false), Ok(()));
    }

    #[test]
    fn only_text_fields_and_only_when_empty() {
        assert!(text_field(UIA_EditControlTypeId));
        assert!(text_field(UIA_ComboBoxControlTypeId));
        assert!(!text_field(UIA_ButtonControlTypeId));
        assert!(empty("") && empty("\n") && empty("\r\n"));
        assert!(!empty(" ") && !empty("draft"));
        assert!(written("hello", "hello") && written("hello\n", "hello"));
        assert!(!written("hello there", "hello") && !written("hell", "hello"));
    }
}
