use std::time::{Duration, Instant};
use windows::Win32::Foundation::E_FAIL;
use windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance};
use windows::Win32::UI::Accessibility::{
    CUIAutomation8, IUIAutomation2, IUIAutomationElement, IUIAutomationInvokePattern,
    PropertyConditionFlags_IgnoreCase, TreeScope_Descendants, UIA_BoundingRectanglePropertyId,
    UIA_ButtonControlTypeId, UIA_CONTROLTYPE_ID, UIA_ControlTypePropertyId,
    UIA_HyperlinkControlTypeId, UIA_InvokePatternId, UIA_IsControlElementPropertyId,
    UIA_IsEnabledPropertyId, UIA_IsOffscreenPropertyId, UIA_IsPasswordPropertyId,
    UIA_ListItemControlTypeId, UIA_MenuItemControlTypeId, UIA_NamePropertyId,
    UIA_ProcessIdPropertyId, UIA_SplitButtonControlTypeId,
};
use windows::Win32::UI::WindowsAndMessaging::GetClassNameW;
use windows::core::Result as ComResult;

use crate::{Failure, Target};

// Any named control that Windows says can be invoked. The app decides which names need a review first.
const CLICKABLE: &[UIA_CONTROLTYPE_ID] = &[
    UIA_ButtonControlTypeId,
    UIA_HyperlinkControlTypeId,
    UIA_MenuItemControlTypeId,
    UIA_SplitButtonControlTypeId,
    UIA_ListItemControlTypeId,
];

struct Button {
    window: isize,
    pid: u32,
    label: String,
    bounds: [i32; 4],
}

pub(crate) struct Preview {
    button: Button,
    expires: Instant,
    // Retain the original only to compare its opaque runtime ID. Never invoke it.
    original: IUIAutomationElement,
    automation: IUIAutomation2,
}

fn clickable_label(label: &str, [left, top, right, bottom]: [i32; 4]) -> Result<String, Failure> {
    if left >= right
        || top >= bottom
        || label.is_empty()
        || label.trim() != label
        || label.encode_utf16().count() > 100
        || label.chars().any(|c| {
            c.is_control()
                || matches!(c, '\u{061c}' | '\u{200b}' | '\u{200e}' | '\u{200f}'
                    | '\u{2028}'..='\u{202e}' | '\u{2066}'..='\u{2069}' | '\u{feff}')
        })
    {
        return Err(Failure::Denied);
    }
    Ok(label.to_owned())
}

// Windows shows a packaged app such as Settings or Calculator inside its own frame window,
// so the app's controls belong to another process than the window they are in.
pub(crate) fn frames_packaged_app(target: &Target) -> bool {
    let mut class = [0u16; 64];
    // SAFETY: The buffer outlives the call, and its length is passed with it.
    let length = unsafe { GetClassNameW(target.hwnd(), &mut class) } as usize;
    String::from_utf16_lossy(&class[..length.min(class.len())]) == "ApplicationFrameWindow"
}

pub(crate) fn automation_client() -> ComResult<IUIAutomation2> {
    // SAFETY: The executor owns an initialized MTA and keeps all UIA interfaces on this thread.
    unsafe {
        let client: IUIAutomation2 = CoCreateInstance(&CUIAutomation8, None, CLSCTX_INPROC_SERVER)?;
        client.SetConnectionTimeout(1000)?;
        client.SetTransactionTimeout(1000)?;
        client.SetAutoSetFocus(false)?;
        Ok(client)
    }
}

fn resolve(
    automation: &IUIAutomation2,
    target: &Target,
    button: &Button,
) -> ComResult<(IUIAutomationElement, IUIAutomationInvokePattern)> {
    // SAFETY: The caller has checked the foreground HWND. Arguments and owned COM interfaces
    // outlive each synchronous call. The Invoke pattern ID matches the requested interface.
    unsafe {
        let root = automation.ElementFromHandle(target.hwnd())?;
        let mut role = automation
            .CreatePropertyCondition(UIA_ControlTypePropertyId, &CLICKABLE[0].0.into())?;
        for kind in &CLICKABLE[1..] {
            role = automation.CreateOrCondition(
                &role,
                &automation.CreatePropertyCondition(UIA_ControlTypePropertyId, &kind.0.into())?,
            )?;
        }
        let condition = automation.CreateAndConditionFromNativeArray(&[
            Some(role),
            Some(automation.CreatePropertyCondition(UIA_IsControlElementPropertyId, &true.into())?),
            Some(automation.CreatePropertyCondition(UIA_IsOffscreenPropertyId, &false.into())?),
            Some(automation.CreatePropertyConditionEx(
                UIA_NamePropertyId,
                &button.label.as_str().into(),
                PropertyConditionFlags_IgnoreCase,
            )?),
        ])?;

        // Read the properties in a single round trip. Repeat the entire search on confirmation.
        let properties = automation.CreateCacheRequest()?;
        for property in [
            UIA_NamePropertyId,
            UIA_BoundingRectanglePropertyId,
            UIA_ProcessIdPropertyId,
            UIA_ControlTypePropertyId,
            UIA_IsControlElementPropertyId,
            UIA_IsOffscreenPropertyId,
            UIA_IsEnabledPropertyId,
            UIA_IsPasswordPropertyId,
        ] {
            properties.AddProperty(property)?;
        }
        properties.AddPattern(UIA_InvokePatternId)?;
        let matches = root.FindAllBuildCache(TreeScope_Descendants, &condition, &properties)?;
        if matches.Length()? != 1 {
            return Err(E_FAIL.into());
        }
        let element = matches.GetElement(0)?;
        let bounds = element.CachedBoundingRectangle()?;
        let name = element.CachedName()?;
        if (element.CachedProcessId()? as u32 != button.pid && !frames_packaged_app(target))
            || !CLICKABLE.contains(&element.CachedControlType()?)
            || !element.CachedIsControlElement()?.as_bool()
            || element.CachedIsOffscreen()?.as_bool()
            || element.CachedIsPassword()?.as_bool()
            || !element.CachedIsEnabled()?.as_bool()
            || [bounds.left, bounds.top, bounds.right, bounds.bottom] != button.bounds
            || name.to_string().to_lowercase() != button.label.to_lowercase()
        {
            return Err(E_FAIL.into());
        }
        let pattern = element.GetCachedPatternAs(UIA_InvokePatternId)?;
        Ok((element, pattern))
    }
}

pub(crate) fn preview(target: &Target, label: &str, bounds: [i32; 4]) -> Result<Preview, Failure> {
    let button = Button {
        window: target.window,
        pid: target.pid,
        label: clickable_label(label, bounds)?,
        bounds,
    };
    target.check()?;
    let automation = automation_client().map_err(|_| Failure::Failed)?;
    let (original, _) = resolve(&automation, target, &button).map_err(|_| Failure::Changed)?;
    target.check()?;
    Ok(Preview {
        button,
        expires: Instant::now() + Duration::from_secs(30),
        original,
        automation,
    })
}

pub(crate) fn invoke(target: &Target, preview: Preview) -> Result<(), Failure> {
    if target.window != preview.button.window || target.pid != preview.button.pid {
        return Err(Failure::Changed);
    }
    if Instant::now() >= preview.expires {
        return Err(Failure::Expired);
    }
    target.check()?;
    let (current, pattern) =
        resolve(&preview.automation, target, &preview.button).map_err(|_| Failure::Changed)?;
    // SAFETY: Both elements are live interfaces from the same client and apartment.
    let same = unsafe {
        preview
            .automation
            .CompareElements(&preview.original, &current)
    }
    .map_err(|_| Failure::Changed)?;
    if !same.as_bool() {
        return Err(Failure::Changed);
    }
    if Instant::now() >= preview.expires {
        return Err(Failure::Expired);
    }
    target.check()?;
    // SAFETY: This pattern belongs to the freshly resolved and revalidated button.
    unsafe { pattern.Invoke() }.map_err(|_| Failure::Failed)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn any_plain_visible_name_is_eligible() {
        let bounds = [-120, -300, -80, -284];
        for label in ["Search", "ZOOM IN", "Delete", "Send (Ctrl-Enter)", "Søk", "Lagre som…"] {
            assert_eq!(clickable_label(label, bounds).ok().as_deref(), Some(label));
        }
        for label in ["", "Settings ", " Settings", "New tab\0", "Hidden\u{202e}label", &"x".repeat(101)] {
            assert!(matches!(clickable_label(label, bounds), Err(Failure::Denied)));
        }
    }

    #[test]
    fn empty_or_inverted_bounds_are_denied() {
        for bounds in [[1, 2, 1, 5], [0, 0, 1, 0], [2, 3, 1, 6], [0, 1, 2, -1]] {
            assert!(matches!(
                clickable_label("settings", bounds),
                Err(Failure::Denied)
            ));
        }
    }
}
