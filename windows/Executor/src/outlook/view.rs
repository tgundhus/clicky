//! The new Outlook desktop app exposes Mail and Calendar as two toggle buttons
//! in a separate Edge WebView. Never look up a label in the message list.
mod today;

use crate::{Failure, Target, activate, button, check_deadline, now};
use serde::Deserialize;
use std::{thread, time::Duration};
use windows::Win32::{
    Foundation::{E_FAIL, HANDLE, HWND},
    UI::{
        Accessibility::*,
        WindowsAndMessaging::{FindWindowExW, IsWindowVisible},
    },
};
use windows::core::{Owned, PCWSTR, Result as ComResult, w};

const APP_ID: &str = "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows";

pub(crate) fn installed(entry: &crate::catalog::Entry) -> bool {
    entry.package == super::FAMILY && entry.id == APP_ID && entry.allowed()
}

pub(crate) fn host_matches(path: &str, family: &str, app_id: &str) -> bool {
    app_id == APP_ID && super::packaged_image(path, family)
}

#[derive(Debug, Clone, Copy, Deserialize, PartialEq)]
#[serde(rename_all = "snake_case")]
enum View {
    Mail,
    Calendar,
    Today,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Request {
    window: isize,
    pid: u32,
    view: View,
}

fn changed(_: windows::core::Error) -> Failure {
    Failure::Changed
}

fn one_window(parent: HWND, class: PCWSTR) -> Result<HWND, Failure> {
    // SAFETY: Each class is a static UTF-16 constant. Require one visible direct child.
    unsafe {
        let child = FindWindowExW(Some(parent), None, class, PCWSTR::null()).map_err(changed)?;
        if !IsWindowVisible(child).as_bool()
            || FindWindowExW(Some(parent), Some(child), class, PCWSTR::null()).is_ok()
        {
            return Err(Failure::Changed);
        }
        Ok(child)
    }
}

fn renderer(target: &Target) -> Result<(HWND, u32), Failure> {
    check_deadline(target.expires)?;
    if activate::eligible(target, false)? != "Outlook Host" {
        return Err(Failure::Changed);
    }
    let widget = one_window(target.hwnd(), w!("Chrome_WidgetWin_0"))?;
    let edge = one_window(widget, w!("Chrome_WidgetWin_1"))?;
    let render = one_window(edge, w!("Chrome_RenderWidgetHostHWND"))?;
    let pid = activate::owner(render)?;
    if activate::owner(widget)? != target.pid || pid == target.pid || activate::owner(edge)? != pid
    {
        return Err(Failure::Changed);
    }
    Ok((render, pid))
}

type Element = IUIAutomationElement;

// The WebView can appear after a newly launched Outlook window has focus.
// Only observations can be repeated. Any foreground change ends the wait.
fn wait_for<T>(target: &Target, mut read: impl FnMut() -> Option<T>) -> Result<T, Failure> {
    let deadline = (now() + 2200).min(target.expires.saturating_sub(150));
    loop {
        target.check()?;
        if let Some(value) = read() {
            target.check()?;
            return Ok(value);
        }
        if now() >= deadline {
            return Err(Failure::Changed);
        }
        thread::sleep(Duration::from_millis(40));
    }
}

struct Window<'a> {
    target: &'a Target,
    _host: Owned<HANDLE>,
    _renderer: Owned<HANDLE>,
    render: HWND,
    pid: u32,
    client: IUIAutomation2,
}

impl<'a> Window<'a> {
    fn bind(target: &'a Target) -> Result<Self, Failure> {
        let (render, pid) = renderer(target)?;
        let host = activate::process(target.pid)?;
        if !host_matches(
            &activate::image(*host)?,
            &activate::package_id(*host, false)?,
            &activate::package_id(*host, true)?,
        ) {
            return Err(Failure::Denied);
        }
        Ok(Self {
            target,
            _host: host,
            _renderer: activate::webview_process(pid)?,
            render,
            pid,
            client: button::automation_client().map_err(|_| Failure::Failed)?,
        })
    }

    fn validate(&self, foreground: bool) -> Result<(), Failure> {
        if renderer(self.target)? != (self.render, self.pid) {
            return Err(Failure::Changed);
        }
        if foreground {
            self.target.check()?;
        }
        Ok(())
    }

    fn child(
        &self,
        parent: &Element,
        role: UIA_CONTROLTYPE_ID,
        key: Option<(UIA_PROPERTY_ID, &str)>,
    ) -> ComResult<Element> {
        // SAFETY: Traverse only immediate UIA children of the validated WebView.
        // Each condition is typed and lives through its synchronous query.
        unsafe {
            let mut condition = self
                .client
                .CreatePropertyCondition(UIA_ControlTypePropertyId, &role.0.into())?;
            if let Some((property, value)) = key {
                let expected = self
                    .client
                    .CreatePropertyCondition(property, &value.into())?;
                condition = self.client.CreateAndCondition(&condition, &expected)?;
            }
            let items = parent.FindAll(TreeScope_Children, &condition)?;
            if items.Length()? != 1 {
                return Err(E_FAIL.into());
            }
            let only = items.GetElement(0)?;
            if only.CurrentProcessId()? as u32 != self.pid || only.CurrentControlType()? != role {
                return Err(E_FAIL.into());
            }
            Ok(only)
        }
    }

    fn group(&self, parent: &Element, id: &str) -> ComResult<Element> {
        self.child(
            parent,
            UIA_GroupControlTypeId,
            Some((UIA_AutomationIdPropertyId, id)),
        )
    }

    fn main(&self) -> ComResult<Element> {
        // SAFETY: HWND belongs to the pinned renderer. Never inspect document text.
        let root = unsafe {
            let root = self.client.ElementFromHandle(self.render)?;
            if root.CurrentProcessId()? as u32 != self.pid
                || root.CurrentNativeWindowHandle()? != self.render
            {
                return Err(E_FAIL.into());
            }
            root
        };
        let pane = self.child(&root, UIA_PaneControlTypeId, None)?;
        self.group(&pane, "app")
    }

    fn rail_button(
        &self,
        rail: &Element,
        id: &str,
        labels: &[&str],
    ) -> ComResult<IUIAutomationTogglePattern> {
        // SAFETY: Only the known app IDs and exact English or Norwegian labels
        // in a matching navigation group may supply the toggle pattern.
        unsafe {
            let condition = self
                .client
                .CreatePropertyCondition(UIA_AutomationIdPropertyId, &id.into())?;
            let found = rail.FindAll(TreeScope_Descendants, &condition)?;
            if found.Length()? != 1 {
                return Err(E_FAIL.into());
            }
            let item = found.GetElement(0)?;
            let name = item.CurrentName()?;
            if !labels.iter().any(|label| name == *label)
                || item.CurrentProcessId()? as u32 != self.pid
                || item.CurrentControlType()? != UIA_ButtonControlTypeId
                || !item.CurrentIsEnabled()?.as_bool()
                || !item.CurrentIsControlElement()?.as_bool()
                || item.CurrentIsOffscreen()?.as_bool()
            {
                return Err(E_FAIL.into());
            }
            let group = self.child(
                rail,
                UIA_GroupControlTypeId,
                Some((UIA_NamePropertyId, &name.to_string())),
            )?;
            let button = self.child(&group, UIA_ButtonControlTypeId, None)?;
            if !self.client.CompareElements(&item, &button)?.as_bool() {
                return Err(E_FAIL.into());
            }
            item.GetCurrentPatternAs(UIA_TogglePatternId)
        }
    }

    fn rail(&self) -> ComResult<Rail> {
        let left = self.main()?;
        let rail = self.child(
            &left,
            UIA_GroupControlTypeId,
            Some((UIA_NamePropertyId, "left-rail-appbar")),
        )?;
        Ok(Rail {
            mail: self.rail_button(
                &rail,
                "ddea774c-382b-47d7-aab5-adc2139a802b",
                &["Mail", "E-post"],
            )?,
            calendar: self.rail_button(
                &rail,
                "8cbeb86f-83e1-43b5-aaba-cd3514322f0b",
                &["Calendar", "Kalender"],
            )?,
        })
    }
}

struct Rail {
    mail: IUIAutomationTogglePattern,
    calendar: IUIAutomationTogglePattern,
}

impl Rail {
    fn current(&self) -> Result<View, Failure> {
        // SAFETY: Only read live state on the two verified app buttons.
        let (mail, calendar) = unsafe {
            (
                self.mail.CurrentToggleState().map_err(changed)?,
                self.calendar.CurrentToggleState().map_err(changed)?,
            )
        };
        Self::selected(mail, calendar)
    }

    fn selected(mail: ToggleState, calendar: ToggleState) -> Result<View, Failure> {
        if mail == ToggleState_On && calendar == ToggleState_Off {
            Ok(View::Mail)
        } else if mail == ToggleState_Off && calendar == ToggleState_On {
            Ok(View::Calendar)
        } else {
            Err(Failure::Changed)
        }
    }
}

impl Request {
    fn app(&self) -> View {
        match self.view {
            View::Mail => View::Mail,
            View::Calendar | View::Today => View::Calendar,
        }
    }

    fn target(&self, expires: u64) -> Target {
        Target {
            window: self.window,
            pid: self.pid,
            expires,
        }
    }

    pub(crate) fn check(self, expires: u64) -> Result<(), Failure> {
        let target = self.target(expires);
        let window = Window::bind(&target)?;
        if window.rail().map_err(changed)?.current()? != self.app() {
            return Err(Failure::Changed);
        }
        if self.view == View::Today {
            window.check_today()?;
        }
        window.validate(false)
    }

    pub(crate) fn navigate(self, expires: u64) -> Result<(), Failure> {
        let target = self.target(expires);
        target.check()?;
        let (window, rail) = wait_for(&target, || {
            let window = Window::bind(&target).ok()?;
            let rail = window.rail().ok()?;
            Some((window, rail))
        })?;
        let button = match self.view {
            View::Mail => &rail.mail,
            View::Calendar | View::Today => &rail.calendar,
        };
        if rail.current()? != self.app() {
            window.validate(true)?;
            // SAFETY: One named app toggle on the verified foreground rail. Never retry a write.
            unsafe { button.Toggle() }.map_err(changed)?;
            wait_for(&target, || {
                let selected = window.rail().ok()?.current().ok()?;
                (selected == self.app()).then_some(())
            })?;
        }
        if self.view == View::Today {
            window.navigate_today()?;
        }
        window.validate(true)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn new_outlook_requires_the_exact_application_identity() {
        let path = r"C:\WindowsApps\Outlook\olk.exe";
        assert!(host_matches(path, super::super::FAMILY, APP_ID));
        assert!(!host_matches(path, super::super::FAMILY, "wrong"));
        assert!(!host_matches(path, "wrong", APP_ID));
        assert!(!host_matches(
            r"C:\WindowsApps\Outlook\fake.exe",
            super::super::FAMILY,
            APP_ID
        ));
    }

    #[test]
    fn exactly_one_of_the_two_views_must_be_selected() {
        assert_eq!(
            Rail::selected(ToggleState_On, ToggleState_Off),
            Ok(View::Mail)
        );
        assert_eq!(
            Rail::selected(ToggleState_Off, ToggleState_On),
            Ok(View::Calendar)
        );
        for (mail, calendar) in [
            (ToggleState_Off, ToggleState_Off),
            (ToggleState_On, ToggleState_On),
            (ToggleState_Indeterminate, ToggleState_On),
            (ToggleState_On, ToggleState_Indeterminate),
        ] {
            assert_eq!(Rail::selected(mail, calendar), Err(Failure::Changed));
        }
    }
}
