use std::time::{Duration, Instant};
use windows::Win32::Foundation::E_FAIL;
use windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance};
use windows::Win32::UI::Accessibility::{
    CUIAutomation8, IUIAutomation2, IUIAutomationElement, IUIAutomationInvokePattern,
    PropertyConditionFlags_IgnoreCase, TreeScope_Descendants, UIA_BoundingRectanglePropertyId,
    UIA_ButtonControlTypeId, UIA_ControlTypePropertyId, UIA_InvokePatternId,
    UIA_IsControlElementPropertyId, UIA_IsEnabledPropertyId, UIA_IsOffscreenPropertyId,
    UIA_IsPasswordPropertyId, UIA_NamePropertyId, UIA_ProcessIdPropertyId,
};
use windows::core::Result as ComResult;

use crate::{Failure, Target};

const NAVIGATION: &[&str] = &[
    "search",
    "help",
    "downloads",
    "refresh",
    "reload",
    "more options",
    "menu",
    "settings",
    "show details",
    "hide details",
    "expand",
    "collapse",
    "find",
    "zoom in",
    "zoom out",
    "new tab",
    "back",
    "forward",
];

struct Button {
    window: isize,
    pid: u32,
    label: &'static str,
    bounds: [i32; 4],
}

pub(crate) struct Preview {
    button: Button,
    expires: Instant,
    // Retain the original only to compare its opaque runtime ID. Never invoke it.
    original: IUIAutomationElement,
    automation: IUIAutomation2,
}

fn allowed_label(
    label: &str,
    [left, top, right, bottom]: [i32; 4],
) -> Result<&'static str, Failure> {
    if left >= right || top >= bottom {
        return Err(Failure::Denied);
    }
    NAVIGATION
        .iter()
        .copied()
        .find(|allowed| allowed.eq_ignore_ascii_case(label))
        .ok_or(Failure::Denied)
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
        let condition = automation.CreateAndConditionFromNativeArray(&[
            Some(automation.CreatePropertyCondition(
                UIA_ControlTypePropertyId,
                &UIA_ButtonControlTypeId.0.into(),
            )?),
            Some(automation.CreatePropertyCondition(UIA_IsControlElementPropertyId, &true.into())?),
            Some(automation.CreatePropertyCondition(UIA_IsOffscreenPropertyId, &false.into())?),
            Some(automation.CreatePropertyConditionEx(
                UIA_NamePropertyId,
                &button.label.into(),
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
        if element.CachedProcessId()? as u32 != button.pid
            || element.CachedControlType()? != UIA_ButtonControlTypeId
            || !element.CachedIsControlElement()?.as_bool()
            || element.CachedIsOffscreen()?.as_bool()
            || element.CachedIsPassword()?.as_bool()
            || !element.CachedIsEnabled()?.as_bool()
            || [bounds.left, bounds.top, bounds.right, bounds.bottom] != button.bounds
            || name.len() != button.label.len()
            || !name.to_string().eq_ignore_ascii_case(button.label)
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
        label: allowed_label(label, bounds)?,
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
    fn only_whole_navigation_labels_are_eligible() {
        let bounds = [-120, -300, -80, -284];
        assert_eq!(allowed_label("Search", bounds).ok(), Some("search"));
        assert_eq!(allowed_label("ZOOM IN", bounds).ok(), Some("zoom in"));
        for label in [
            "",
            "Settings ",
            "Search and send",
            "Delete",
            "New tab\0",
            "ſearch",
        ] {
            assert!(matches!(allowed_label(label, bounds), Err(Failure::Denied)));
        }
    }

    #[test]
    fn empty_or_inverted_bounds_are_denied() {
        for bounds in [[1, 2, 1, 5], [0, 0, 1, 0], [2, 3, 1, 6], [0, 1, 2, -1]] {
            assert!(matches!(
                allowed_label("settings", bounds),
                Err(Failure::Denied)
            ));
        }
    }
}
