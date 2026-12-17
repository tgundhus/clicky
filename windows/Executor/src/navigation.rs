//! A screen planner can choose a previously observed control. Its operation
//! must be supported by the control's current UIA pattern and state.
use crate::{Failure, Target, activate, button, mattermost};
use serde::Deserialize;
use windows::Win32::{
    Foundation::E_FAIL,
    System::{Ole::SafeArrayDestroy, Variant::VT_BOOL},
    UI::Accessibility::*,
};
use windows::core::Result as ComResult;

#[derive(Clone, Copy, Deserialize, PartialEq)]
#[serde(rename_all = "snake_case")]
pub(crate) enum Operation {
    Focus,
    Select,
    Expand,
    Collapse,
    Picker,
    PeopleFocus,
}

impl Operation {
    fn roles(self) -> &'static [UIA_CONTROLTYPE_ID] {
        match self {
            Self::Focus => &[UIA_EditControlTypeId],
            Self::Select => &[UIA_TabItemControlTypeId],
            Self::Expand | Self::Collapse => &[
                UIA_ToolBarControlTypeId,
                UIA_ButtonControlTypeId,
                UIA_MenuItemControlTypeId,
                UIA_TreeItemControlTypeId,
            ],
            Self::Picker | Self::PeopleFocus => &[], // App-specific verification required.
        }
    }

    fn allows(self, state: ExpandCollapseState) -> bool {
        (self == Self::Expand && state == ExpandCollapseState_Collapsed)
            || (self == Self::Collapse && state == ExpandCollapseState_Expanded)
    }
}

pub(crate) struct Observation<'a> {
    label: &'a str,
    id: Vec<i32>,
    bounds: [i32; 4],
}

impl<'a> Observation<'a> {
    fn parse(label: &'a str, runtime_id: &str, bounds: [i32; 4]) -> Result<Self, Failure> {
        let [left, top, right, bottom] = bounds;
        if left >= right
            || top >= bottom
            || label.trim().is_empty()
            || label.encode_utf16().count() > 128
            || label.chars().any(|c| {
                c.is_control()
                    || matches!(c, '\u{061c}' | '\u{200b}' | '\u{200e}' | '\u{200f}'
                        | '\u{2028}'..='\u{202e}' | '\u{2066}'..='\u{2069}' | '\u{feff}')
            })
            || runtime_id.len() > 767
        {
            return Err(Failure::Denied);
        }
        let mut id = Vec::new();
        for part in runtime_id.split('.') {
            let value = part.parse::<i32>().map_err(|_| Failure::Denied)?;
            if value.to_string() != part || id.len() == 64 {
                return Err(Failure::Denied);
            }
            id.push(value);
        }
        Ok(Self { label, id, bounds })
    }

    pub(crate) fn check(
        &self,
        client: &IUIAutomation2,
        item: &IUIAutomationElement,
    ) -> ComResult<()> {
        // SAFETY: The element belongs to this session. Neither caller nor provider
        // supplies pointers. Both returned arrays are owned and destroyed once.
        unsafe {
            let observed = client.IntNativeArrayToSafeArray(&self.id)?;
            if observed.is_null() {
                return Err(E_FAIL.into());
            }
            let same = match item.GetRuntimeId() {
                Ok(current) if !current.is_null() => {
                    let result = client.CompareRuntimeIds(observed, current);
                    let _ = SafeArrayDestroy(current);
                    result.is_ok_and(|ok| ok.as_bool())
                }
                _ => false,
            };
            SafeArrayDestroy(observed)?;
            if !same {
                return Err(E_FAIL.into());
            }
            let rect = item.CurrentBoundingRectangle()?;
            let password = item.GetCurrentPropertyValueEx(UIA_IsPasswordPropertyId, true)?;
            if [rect.left, rect.top, rect.right, rect.bottom] != self.bounds
                || item.CurrentName()? != self.label
                || !item.CurrentIsControlElement()?.as_bool()
                || !item.CurrentIsEnabled()?.as_bool()
                || item.CurrentIsOffscreen()?.as_bool()
                || password.vt() != VT_BOOL
                || bool::try_from(&password)?
            {
                return Err(E_FAIL.into());
            }
        }
        Ok(())
    }
}

fn resolve(
    client: &IUIAutomation2,
    target: &Target,
    operation: Operation,
    observed: &Observation<'_>,
) -> ComResult<IUIAutomationElement> {
    // SAFETY: Resolve within the checked foreground root only. Windows owns
    // the UIA objects. All temporary variants live through their calls.
    unsafe {
        let root = client.ElementFromHandle(target.hwnd())?;
        if root.CurrentNativeWindowHandle()? != target.hwnd()
            || root.CurrentProcessId()? as u32 != target.pid
        {
            return Err(E_FAIL.into());
        }
        let mut roles = operation
            .roles()
            .iter()
            .map(|role| client.CreatePropertyCondition(UIA_ControlTypePropertyId, &role.0.into()));
        let mut role = roles.next().ok_or(E_FAIL)??;
        for next in roles {
            role = client.CreateOrCondition(&role, &next?)?;
        }
        let condition = client.CreateAndConditionFromNativeArray(&[
            Some(role),
            Some(client.CreatePropertyCondition(UIA_IsControlElementPropertyId, &true.into())?),
            Some(client.CreatePropertyCondition(UIA_IsOffscreenPropertyId, &false.into())?),
            Some(client.CreatePropertyConditionEx(
                UIA_NamePropertyId,
                &observed.label.into(),
                PropertyConditionFlags_IgnoreCase,
            )?),
        ])?;
        let matches = root.FindAll(TreeScope_Descendants, &condition)?;
        if matches.Length()? != 1 {
            return Err(E_FAIL.into());
        }
        let item = matches.GetElement(0)?;
        if item.CurrentProcessId()? as u32 != target.pid
            || !operation.roles().contains(&item.CurrentControlType()?)
        {
            return Err(E_FAIL.into());
        }
        observed.check(client, &item)?;
        Ok(item)
    }
}

pub(crate) fn run(
    target: &Target,
    operation: Operation,
    label: &str,
    runtime_id: &str,
    bounds: [i32; 4],
) -> Result<(), Failure> {
    let observed = Observation::parse(label, runtime_id, bounds)?;
    target.check()?;
    if matches!(operation, Operation::Picker | Operation::PeopleFocus) {
        return mattermost::navigate_picker(target, operation, &observed);
    }
    let _process = activate::process(target.pid)?;
    let client = button::automation_client().map_err(|_| Failure::Failed)?;
    let item = resolve(&client, target, operation, &observed).map_err(|_| Failure::Changed)?;
    // SAFETY: The element, foreground process and operation-specific role are
    // verified. Only the exact pattern may run, once, from the required state.
    unsafe {
        match operation {
            Operation::Focus => {
                if !item
                    .CurrentIsKeyboardFocusable()
                    .map_err(|_| Failure::Changed)?
                    .as_bool()
                    || item
                        .CurrentHasKeyboardFocus()
                        .map_err(|_| Failure::Changed)?
                        .as_bool()
                {
                    return Err(Failure::Changed);
                }
                target.check()?;
                item.SetFocus()
            }
            Operation::Select => {
                let tab = item
                    .GetCurrentPatternAs::<IUIAutomationSelectionItemPattern>(
                        UIA_SelectionItemPatternId,
                    )
                    .map_err(|_| Failure::Changed)?;
                if tab
                    .CurrentIsSelected()
                    .map_err(|_| Failure::Changed)?
                    .as_bool()
                {
                    return Err(Failure::Changed);
                }
                target.check()?;
                tab.Select()
            }
            Operation::Expand | Operation::Collapse => {
                let panel = item
                    .GetCurrentPatternAs::<IUIAutomationExpandCollapsePattern>(
                        UIA_ExpandCollapsePatternId,
                    )
                    .map_err(|_| Failure::Changed)?;
                let state = panel
                    .CurrentExpandCollapseState()
                    .map_err(|_| Failure::Changed)?;
                if !operation.allows(state) {
                    return Err(Failure::Changed);
                }
                target.check()?;
                if operation == Operation::Expand {
                    panel.Expand()
                } else {
                    panel.Collapse()
                }
            }
            Operation::Picker | Operation::PeopleFocus => return Err(Failure::Denied),
        }
    }
    .map_err(|_| Failure::Failed)?;
    target.check()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exact_observations_require_canonical_ids_and_visible_bounds() {
        let bounds = [-180, -90, -12, 32];
        let observed = Observation::parse("Velg År", "42.-2147483648.0.987", bounds).unwrap();
        assert_eq!(observed.id, vec![42, i32::MIN, 0, 987]);
        for id in [
            "",
            "42.",
            "1.2.3.",
            "a4",
            "01.2",
            "-0",
            "+2",
            "4.-2147483649",
        ] {
            assert!(Observation::parse("Search", id, bounds).is_err());
        }
        assert!(Observation::parse("Search", &("2.".repeat(64) + "2"), bounds).is_err());
        for label in [
            "",
            "  ",
            "Search\0",
            "Hidden\u{202e}label",
            &"x".repeat(129),
        ] {
            assert!(Observation::parse(label, "1.2", bounds).is_err());
        }
        for bad in [[1, 1, 1, 2], [3, 1, 2, 3], [1, 2, 3, 1]] {
            assert!(Observation::parse("Search", "1.2", bad).is_err());
        }
    }

    #[test]
    fn roles_and_disclosure_state_are_operation_specific() {
        assert_eq!(Operation::Focus.roles(), [UIA_EditControlTypeId]);
        assert_eq!(Operation::Select.roles(), [UIA_TabItemControlTypeId]);
        assert!(Operation::Picker.roles().is_empty());
        assert!(Operation::PeopleFocus.roles().is_empty());
        for op in [Operation::Expand, Operation::Collapse] {
            assert!(!op.roles().contains(&UIA_HyperlinkControlTypeId));
            assert!(!op.allows(ExpandCollapseState_LeafNode));
            assert!(!op.allows(ExpandCollapseState_PartiallyExpanded));
            assert_eq!(
                op.allows(ExpandCollapseState_Collapsed),
                op == Operation::Expand
            );
            assert_eq!(
                op.allows(ExpandCollapseState_Expanded),
                op == Operation::Collapse
            );
        }
    }
}
