import QtQuick
import QtTest
import "../../jkcnsl-cache/android/qml" as App

TestCase {
    name: "ScheduleDate"
    when: windowShown

    QtObject {
        id: settings
        property string theme: "navy"
        property string serverUrl: "http://localhost"
    }
    QtObject {
        id: scheduleService
        property bool loading: false
        property string error: ""
        property var scheduleData: ({})
        property var requests: []
        function fetch(url, date) { requests.push(date) }
    }

    App.SchedulePage { id: page; width: 360; height: 640 }

    function test_serverBroadcastDay() {
        compare(scheduleService.requests.length, 1)
        compare(scheduleService.requests[0], "")
        compare(page.calcNowX(), -1)
        scheduleService.scheduleData = {
            date: "2026-12-31", startAt: "2026-12-31T05:00:00+09:00",
            endAt: "2027-01-01T05:00:00+09:00", channels: []
        }
        compare(page.displayDate, "2026-12-31")
        page.selectedDate = page.shiftDate(page.displayDate, 1)
        compare(page.displayDate, "2027-01-01")
        page.showToday()
        page.showToday()
        compare(scheduleService.requests, ["", "2027-01-01", "", ""])
    }
}
