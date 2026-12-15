package com.bzlink.master.input

import android.view.KeyEvent

/**
 * Maps Android key codes to Windows virtual-key codes expected by BzLink.Client
 * (SendInput wVk). Letters/digits align with ASCII; specials match Win32 VK_*.
 */
object WindowsVkMapper {
    fun fromAndroidKeyCode(keyCode: Int): UShort? {
        val mapped = when (keyCode) {
            KeyEvent.KEYCODE_A -> 0x41
            KeyEvent.KEYCODE_B -> 0x42
            KeyEvent.KEYCODE_C -> 0x43
            KeyEvent.KEYCODE_D -> 0x44
            KeyEvent.KEYCODE_E -> 0x45
            KeyEvent.KEYCODE_F -> 0x46
            KeyEvent.KEYCODE_G -> 0x47
            KeyEvent.KEYCODE_H -> 0x48
            KeyEvent.KEYCODE_I -> 0x49
            KeyEvent.KEYCODE_J -> 0x4A
            KeyEvent.KEYCODE_K -> 0x4B
            KeyEvent.KEYCODE_L -> 0x4C
            KeyEvent.KEYCODE_M -> 0x4D
            KeyEvent.KEYCODE_N -> 0x4E
            KeyEvent.KEYCODE_O -> 0x4F
            KeyEvent.KEYCODE_P -> 0x50
            KeyEvent.KEYCODE_Q -> 0x51
            KeyEvent.KEYCODE_R -> 0x52
            KeyEvent.KEYCODE_S -> 0x53
            KeyEvent.KEYCODE_T -> 0x54
            KeyEvent.KEYCODE_U -> 0x55
            KeyEvent.KEYCODE_V -> 0x56
            KeyEvent.KEYCODE_W -> 0x57
            KeyEvent.KEYCODE_X -> 0x58
            KeyEvent.KEYCODE_Y -> 0x59
            KeyEvent.KEYCODE_Z -> 0x5A

            KeyEvent.KEYCODE_0, KeyEvent.KEYCODE_NUMPAD_0 -> 0x30
            KeyEvent.KEYCODE_1, KeyEvent.KEYCODE_NUMPAD_1 -> 0x31
            KeyEvent.KEYCODE_2, KeyEvent.KEYCODE_NUMPAD_2 -> 0x32
            KeyEvent.KEYCODE_3, KeyEvent.KEYCODE_NUMPAD_3 -> 0x33
            KeyEvent.KEYCODE_4, KeyEvent.KEYCODE_NUMPAD_4 -> 0x34
            KeyEvent.KEYCODE_5, KeyEvent.KEYCODE_NUMPAD_5 -> 0x35
            KeyEvent.KEYCODE_6, KeyEvent.KEYCODE_NUMPAD_6 -> 0x36
            KeyEvent.KEYCODE_7, KeyEvent.KEYCODE_NUMPAD_7 -> 0x37
            KeyEvent.KEYCODE_8, KeyEvent.KEYCODE_NUMPAD_8 -> 0x38
            KeyEvent.KEYCODE_9, KeyEvent.KEYCODE_NUMPAD_9 -> 0x39

            KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER -> 0x0D
            KeyEvent.KEYCODE_DEL -> 0x08 // Backspace
            KeyEvent.KEYCODE_FORWARD_DEL -> 0x2E // Delete
            KeyEvent.KEYCODE_TAB -> 0x09
            KeyEvent.KEYCODE_ESCAPE -> 0x1B
            KeyEvent.KEYCODE_SPACE -> 0x20
            KeyEvent.KEYCODE_SHIFT_LEFT, KeyEvent.KEYCODE_SHIFT_RIGHT -> 0x10
            KeyEvent.KEYCODE_CTRL_LEFT, KeyEvent.KEYCODE_CTRL_RIGHT -> 0x11
            KeyEvent.KEYCODE_ALT_LEFT, KeyEvent.KEYCODE_ALT_RIGHT -> 0x12
            KeyEvent.KEYCODE_CAPS_LOCK -> 0x14
            KeyEvent.KEYCODE_DPAD_LEFT -> 0x25
            KeyEvent.KEYCODE_DPAD_UP -> 0x26
            KeyEvent.KEYCODE_DPAD_RIGHT -> 0x27
            KeyEvent.KEYCODE_DPAD_DOWN -> 0x28
            KeyEvent.KEYCODE_MOVE_HOME -> 0x24
            KeyEvent.KEYCODE_MOVE_END -> 0x23
            KeyEvent.KEYCODE_PAGE_UP -> 0x21
            KeyEvent.KEYCODE_PAGE_DOWN -> 0x22
            KeyEvent.KEYCODE_INSERT -> 0x2D

            KeyEvent.KEYCODE_F1 -> 0x70
            KeyEvent.KEYCODE_F2 -> 0x71
            KeyEvent.KEYCODE_F3 -> 0x72
            KeyEvent.KEYCODE_F4 -> 0x73
            KeyEvent.KEYCODE_F5 -> 0x74
            KeyEvent.KEYCODE_F6 -> 0x75
            KeyEvent.KEYCODE_F7 -> 0x76
            KeyEvent.KEYCODE_F8 -> 0x77
            KeyEvent.KEYCODE_F9 -> 0x78
            KeyEvent.KEYCODE_F10 -> 0x79
            KeyEvent.KEYCODE_F11 -> 0x7A
            KeyEvent.KEYCODE_F12 -> 0x7B

            KeyEvent.KEYCODE_COMMA -> 0xBC
            KeyEvent.KEYCODE_PERIOD -> 0xBE
            KeyEvent.KEYCODE_SLASH -> 0xBF
            KeyEvent.KEYCODE_SEMICOLON -> 0xBA
            KeyEvent.KEYCODE_APOSTROPHE -> 0xDE
            KeyEvent.KEYCODE_LEFT_BRACKET -> 0xDB
            KeyEvent.KEYCODE_RIGHT_BRACKET -> 0xDD
            KeyEvent.KEYCODE_BACKSLASH -> 0xDC
            KeyEvent.KEYCODE_MINUS -> 0xBD
            KeyEvent.KEYCODE_EQUALS -> 0xBB
            KeyEvent.KEYCODE_GRAVE -> 0xC0

            else -> null
        }
        return mapped?.toUShort()
    }
}
