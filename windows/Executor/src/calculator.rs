//! Windows Calculator: clear it, then press its own digit and operator buttons for one sum.
//! Buttons are found by Calculator's fixed automation IDs inside the verified package process.
use crate::{Failure, Target, activate, button};
use windows::Win32::{Foundation::E_FAIL, UI::Accessibility::*};
use windows::core::Result as ComResult;

const FAMILY: &str = "Microsoft.WindowsCalculator_8wekyb3d8bbwe";

fn button_id(key: char) -> Option<&'static str> {
    Some(match key {
        '0' => "num0Button",
        '1' => "num1Button",
        '2' => "num2Button",
        '3' => "num3Button",
        '4' => "num4Button",
        '5' => "num5Button",
        '6' => "num6Button",
        '7' => "num7Button",
        '8' => "num8Button",
        '9' => "num9Button",
        '.' => "decimalSeparatorButton",
        '+' => "plusButton",
        '-' => "minusButton",
        '*' => "multiplyButton",
        '/' => "divideButton",
        '=' => "equalButton",
        _ => return None,
    })
}

// One sum: it starts with a digit, ends with the only equals sign and has nothing but digits and operators.
fn valid(keys: &str) -> bool {
    (3..=48).contains(&keys.len())
        && keys.starts_with(|key: char| key.is_ascii_digit())
        && keys.ends_with('=')
        && keys.matches('=').count() == 1
        && keys.chars().all(|key| button_id(key).is_some())
}

fn find(
    client: &IUIAutomation2,
    root: &IUIAutomationElement,
    id: &str,
) -> ComResult<(IUIAutomationElement, u32)> {
    // SAFETY: Arguments and owned COM interfaces outlive each synchronous call on this thread.
    unsafe {
        let condition = client.CreateAndCondition(
            &client.CreatePropertyCondition(UIA_AutomationIdPropertyId, &id.into())?,
            &client.CreatePropertyCondition(
                UIA_ControlTypePropertyId,
                &UIA_ButtonControlTypeId.0.into(),
            )?,
        )?;
        let matches = root.FindAll(TreeScope_Descendants, &condition)?;
        if matches.Length()? != 1 {
            return Err(E_FAIL.into());
        }
        let found = matches.GetElement(0)?;
        if !found.CurrentIsEnabled()?.as_bool() || found.CurrentIsOffscreen()?.as_bool() {
            return Err(E_FAIL.into());
        }
        let pid = found.CurrentProcessId()? as u32;
        Ok((found, pid))
    }
}

pub(crate) fn press(target: &Target, keys: &str) -> Result<(), Failure> {
    if !valid(keys) {
        return Err(Failure::Denied);
    }
    target.check()?;
    let client = button::automation_client().map_err(|_| Failure::Failed)?;
    // SAFETY: The foreground HWND was checked above and is rechecked before every press.
    let root = unsafe { client.ElementFromHandle(target.hwnd()) }.map_err(|_| Failure::Changed)?;
    let mut app = None;
    let ids = ["clearButton"]
        .into_iter()
        .chain(keys.chars().filter_map(button_id));
    for id in ids {
        target.check()?;
        let (found, pid) = find(&client, &root, id).map_err(|_| Failure::Changed)?;
        match &app {
            Some((owner, _)) if *owner == pid => {}
            Some(_) => return Err(Failure::Changed),
            None => {
                // The owned handle pins Calculator's process until the last press.
                let process = activate::process(pid)?;
                if activate::package_id(*process, false)? != FAMILY {
                    return Err(Failure::Denied);
                }
                app = Some((pid, process));
            }
        }
        // SAFETY: The Invoke pattern belongs to the button resolved and checked just above.
        unsafe {
            found
                .GetCurrentPatternAs::<IUIAutomationInvokePattern>(UIA_InvokePatternId)
                .map_err(|_| Failure::Changed)?
                .Invoke()
                .map_err(|_| Failure::Failed)?;
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_one_plain_sum() {
        for keys in ["12*8=", "3.5+2.25=", "144/12=", "250-75=", "200*0.15="] {
            assert!(valid(keys), "{keys}");
        }
        for keys in [
            "",
            "=",
            "12*8",
            "12*8==",
            "1=2=",
            "-5+2=",
            "12x8=",
            "12*8=\n",
            "2^8=",
            "calc=",
            &format!("{}=", "9".repeat(48)),
        ] {
            assert!(!valid(keys), "{keys}");
        }
        let target = Target {
            window: 0,
            pid: 0,
            expires: 0,
        };
        assert_eq!(press(&target, "delete"), Err(Failure::Denied));
        assert_ne!(press(&target, "1+1="), Ok(()));
    }
}
