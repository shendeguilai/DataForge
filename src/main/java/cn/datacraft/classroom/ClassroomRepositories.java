package cn.datacraft.classroom;

import org.springframework.data.jpa.repository.*;
import org.springframework.transaction.annotation.Transactional;
import java.util.*;

interface ClassroomRooms extends JpaRepository<ClassroomRoom, String> {
    List<ClassroomRoom> findAllByOrderByName();
}

interface ClassroomSeats extends JpaRepository<ClassroomSeat, String> {
    List<ClassroomSeat> findByRoomIdOrderByNumber(String roomId);
    Optional<ClassroomSeat> findByPairHash(String hash);
    Optional<ClassroomSeat> findByDeviceHash(String hash);
}

interface ClassroomVisits extends JpaRepository<ClassroomVisit, String> {
    List<ClassroomVisit> findTop50ByRoomIdOrderByRequestedAtDesc(String roomId);

    @Modifying @Transactional
    @Query("update ClassroomVisit v set v.outcome='RESTARTED', v.endedAt=:now where v.endedAt is null")
    void closeInterrupted(long now);

    @Modifying @Transactional
    @Query("delete from ClassroomVisit v where v.endedAt < :cutoff")
    void purge(long cutoff);
}
