//! Check the date selection widget and the separate Today command. The
//! mini-calendar highlights a whole week, so a selected day cell alone
//! cannot prove which date is active. Never touch the calendar event grid.
use super::{View, Window, changed, wait_for};
use crate::Failure;
use windows::Win32::{Foundation::E_FAIL, UI::Accessibility::*};
use windows::core::Result as ComResult;

struct Today {
    selected: bool,
    button: IUIAutomationInvokePattern,
}

// Outlook owns the calendar time zone. Its grid explicitly labels both the
// selected day and today's date. Require the toolbar to name that same day.
fn selected(label: &str, command: &str) -> Option<bool> {
    let (selection, current, prefix) = if command.starts_with("Go to today ") {
        (", Selected date ", ", Today's date ", "Go to today ")
    } else {
        (", Valgt dato ", ", Dagens dato ", "Gå til i dag ")
    };
    let (_, dates) = label.split_once(selection)?;
    let (active, today) = dates.split_once(current)?;
    let date = |text: &str| {
        (8..=48).contains(&text.len())
            && text.chars().filter(|c| c.is_ascii_digit()).count() >= 5
            && text
                .chars()
                .all(|c| c.is_alphanumeric() || matches!(c, ' ' | ',' | '.' | '-' | '/'))
    };
    if date(active) && date(today) && command.strip_prefix(prefix)? == today {
        Some(active == today)
    } else {
        None
    }
}

impl Window<'_> {
    fn calendar_date(&self) -> ComResult<Today> {
        let app = self.main()?;
        let picker = self.group(&app, "Jump to date selection-region")?;
        let month = self.child(&picker, UIA_GroupControlTypeId, None)?;
        let grid = self.child(&month, UIA_DataGridControlTypeId, None)?;
        let toolbar = self.child(&app, UIA_ToolBarControlTypeId, None)?;
        // SAFETY: Only inspect the date picker and its sibling toolbar in the
        // verified WebView. The only actionable element is a visible Today button.
        unsafe {
            if !grid
                .CurrentClassName()?
                .to_string()
                .starts_with("fui-CalendarDayGrid__table ")
                || !toolbar
                    .CurrentClassName()?
                    .to_string()
                    .starts_with("fui-Toolbar ")
                || grid.CurrentIsOffscreen()?.as_bool()
                || toolbar.CurrentIsOffscreen()?.as_bool()
            {
                return Err(E_FAIL.into());
            }
            let buttons = self.client.CreatePropertyCondition(
                UIA_ControlTypePropertyId,
                &UIA_ButtonControlTypeId.0.into(),
            )?;
            let items = toolbar.FindAll(TreeScope_Children, &buttons)?;
            if items.Length()? != 4 {
                return Err(E_FAIL.into());
            }
            let button = items.GetElement(0)?;
            if button.CurrentProcessId()? as u32 != self.pid
                || !button.CurrentIsControlElement()?.as_bool()
                || !button.CurrentIsEnabled()?.as_bool()
                || button.CurrentIsOffscreen()?.as_bool()
            {
                return Err(E_FAIL.into());
            }
            let selected = selected(
                &grid.CurrentName()?.to_string(),
                &button.CurrentName()?.to_string(),
            )
            .ok_or(E_FAIL)?;
            Ok(Today {
                selected,
                button: button.GetCurrentPatternAs(UIA_InvokePatternId)?,
            })
        }
    }

    pub(super) fn check_today(&self) -> Result<(), Failure> {
        if self.calendar_date().map_err(changed)?.selected {
            Ok(())
        } else {
            Err(Failure::Changed)
        }
    }

    pub(super) fn navigate_today(&self) -> Result<(), Failure> {
        let day = wait_for(self.target, || self.calendar_date().ok())?;
        if !day.selected {
            if self.rail().map_err(changed)?.current()? != View::Calendar {
                return Err(Failure::Changed);
            }
            self.validate(true)?;
            // SAFETY: The today command matched the independent calendar date.
            // Invoke once, then poll only the date and app selection.
            unsafe { day.button.Invoke() }.map_err(changed)?;
            wait_for(self.target, || self.check_today().ok())?;
        }
        if self.rail().map_err(changed)?.current()? != View::Calendar {
            return Err(Failure::Changed);
        }
        self.validate(true)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn today_requires_an_exact_selected_date_and_independent_toolbar_match() {
        let command = "Go to today December 17, 2026";
        let text = "2026 December, Selected date December 17, 2026, Today's date December 17, 2026";
        assert_eq!(selected(text, command), Some(true));
        assert_eq!(
            selected(&text.replacen("17", "16", 1), command),
            Some(false)
        );
        assert_eq!(selected(text, "Go to today December 17, 2025"), None);
        assert_eq!(selected(text, "Go to next week December 17, 2026"), None);
        assert_eq!(selected("", command), None);
        assert_eq!(
            selected("December, Selected date , Today's date ", "Go to today "),
            None
        );
    }
}
